# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

<#
.SYNOPSIS
    Fails unless every package carries both Roslyn builds of its analyzers, each where the SDK looks for it.

.DESCRIPTION
    Every analyzer and generator is built twice (#2989): against the latest Roslyn, the compiler the repository builds
    with, and against the baseline Roslyn, the compiler of the oldest SDK the packages support. A compiler cannot load an
    analyzer built against a newer Roslyn than its own (CS8032), so each package carries both, in
    analyzers/dotnet/roslyn<major.minor>/cs, and the SDK loads the newest folder its compiler can. The two versions
    are WhizbangRoslynBaselineVersion and WhizbangRoslynLatestVersion in Directory.Packages.props.

    For each .nupkg in the directory this checks that:
    - every analyzer is in a roslyn<major.minor>/cs folder (an unversioned analyzers/dotnet/cs one is loaded by every
      compiler, beside the versioned one);
    - a package that carries analyzers carries exactly the baseline and the latest folder, and a generator package
      (an id ending in .Generators) carries analyzers;
    - both folders hold the same files;
    - each assembly references the Roslyn its folder names, so the latest build cannot be packed as the baseline.

    verify-packages runs it on every pack and publish path. Each problem is a GitHub error annotation.

.PARAMETER Path
    The directory holding the .nupkg files.

.PARAMETER PackagesProps
    The Directory.Packages.props to read the two Roslyn versions from. Defaults to the repository's.

.EXAMPLE
    pwsh .github/scripts/Test-AnalyzerPackageLayout.ps1 -Path ./packages
#>
param(
  [string]$Path = './packages',
  [string]$PackagesProps = (Join-Path $PSScriptRoot '..' '..' 'Directory.Packages.props')
)

Set-StrictMode -Version Latest

function Get-RoslynApiVersion {
  <#
  .SYNOPSIS
      The baseline and latest Roslyn as the SDK names its analyzer folders: major.minor.
  #>
  param([string]$PackagesProps = (Join-Path $PSScriptRoot '..' '..' 'Directory.Packages.props'))
  [xml]$xml = Get-Content -Raw -LiteralPath $PackagesProps
  $versions = [ordered]@{}
  foreach ($name in 'Baseline', 'Latest') {
    $node = $xml.SelectSingleNode("//WhizbangRoslyn$($name)Version")
    if (-not $node) { throw "$PackagesProps sets no WhizbangRoslyn$($name)Version." }
    $versions[$name] = ([version]$node.InnerText.Trim()).ToString(2)
  }
  return [pscustomobject]$versions
}

function Get-RoslynReference {
  <#
  .SYNOPSIS
      The Microsoft.CodeAnalysis assemblies an assembly references, each with the major.minor it references.
  #>
  param([Parameter(Mandatory)][byte[]]$Bytes)
  $pe = [System.Reflection.PortableExecutable.PEReader]::new([System.Collections.Immutable.ImmutableArray]::Create[byte]($Bytes))
  try {
    $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    foreach ($handle in $reader.AssemblyReferences) {
      $reference = $reader.GetAssemblyReference($handle)
      $name = $reader.GetString($reference.Name)
      if ($name -like 'Microsoft.CodeAnalysis*') {
        [pscustomobject]@{ Name = $name; Version = $reference.Version.ToString(2) }
      }
    }
  } finally { $pe.Dispose() }
}

function Test-AnalyzerPackage {
  <#
  .SYNOPSIS
      The problems with one package's analyzers, one string each; nothing when it is right.
  .PARAMETER Entries
      The package's files, path to bytes.
  #>
  param(
    [Parameter(Mandatory)][string]$Id,
    [Parameter(Mandatory)][System.Collections.IDictionary]$Entries,
    [Parameter(Mandatory)]$Expected
  )
  $expectedFolders = @($Expected.Baseline, $Expected.Latest)
  $folders = [ordered]@{}
  foreach ($path in @($Entries.Keys | Where-Object { $_ -like 'analyzers/*' })) {
    if ($path -notmatch '^analyzers/dotnet/roslyn(?<version>\d+\.\d+)/cs/(?<file>[^/]+)$') {
      "$path is not in an analyzers/dotnet/roslyn<major.minor>/cs folder; every compiler would load it"
      continue
    }
    $version = $Matches.version
    $file = $Matches.file
    if ($version -notin $expectedFolders) {
      "$path is a build for roslyn$version, neither the baseline (roslyn$($Expected.Baseline)) nor the latest (roslyn$($Expected.Latest))"
      continue
    }
    if (-not $folders.Contains($version)) { $folders[$version] = [System.Collections.Generic.List[string]]::new() }
    $folders[$version].Add($file)
    if ($file -like '*.dll') {
      foreach ($reference in @(Get-RoslynReference -Bytes $Entries[$path])) {
        if ($reference.Version -ne $version) {
          "$path is built against $($reference.Name) $($reference.Version), not the roslyn$version its folder names"
        }
      }
    }
  }
  if ($folders.Count -eq 0) {
    if ($Id -like '*.Generators') { "$Id is a generator package and carries no analyzers" }
    return
  }
  foreach ($version in $expectedFolders) {
    if (-not $folders.Contains($version)) { "$Id has no roslyn$version build (analyzers/dotnet/roslyn$version/cs)" }
  }
  foreach ($version in @($folders.Keys)) {
    foreach ($other in @($folders.Keys | Where-Object { $_ -ne $version })) {
      foreach ($file in @($folders[$version] | Where-Object { $_ -notin $folders[$other] })) {
        "$Id carries $file in roslyn$version but not in roslyn$other"
      }
    }
  }
}

function Get-PackageId {
  <#
  .SYNOPSIS
      A package's id from its file name, <id>.<version>.nupkg; the version starts at the first numeric segment.
  #>
  param([Parameter(Mandatory)][string]$FileName)
  return ([System.IO.Path]::GetFileNameWithoutExtension($FileName) -replace '\.\d+\.\d+\.\d+(-.*)?$', '')
}

function Invoke-AnalyzerPackageLayoutCheck {
  <#
  .SYNOPSIS
      Checks every .nupkg in a directory, writes an error annotation per problem, and returns the exit code: 0 or 1.
  #>
  param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$PackagesProps)
  $expected = Get-RoslynApiVersion -PackagesProps $PackagesProps
  $packages = @(Get-ChildItem -LiteralPath $Path -Filter '*.nupkg' -File)
  if ($packages.Count -eq 0) {
    Write-Host "::error::No packages in $Path to check."
    return 1
  }
  $problems = 0
  foreach ($package in $packages) {
    $id = Get-PackageId $package.Name
    $entries = [ordered]@{}
    $zip = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
      foreach ($entry in $zip.Entries) {
        $memory = [System.IO.MemoryStream]::new()
        $stream = $entry.Open()
        try { $stream.CopyTo($memory) } finally { $stream.Dispose() }
        $entries[$entry.FullName] = $memory.ToArray()
      }
    } finally { $zip.Dispose() }
    foreach ($problem in @(Test-AnalyzerPackage -Id $id -Entries $entries -Expected $expected)) {
      Write-Host "::error::$id $problem"
      $problems++
    }
  }
  if ($problems -gt 0) {
    Write-Host "::error::$problems analyzer layout problem(s); each package carries roslyn$($expected.Baseline) and roslyn$($expected.Latest) builds (#2989)."
    return 1
  }
  Write-Host "$($packages.Count) packages checked: every analyzer is built for roslyn$($expected.Baseline) and roslyn$($expected.Latest), each in its own folder."
  return 0
}

if ($MyInvocation.InvocationName -eq '.') { return }

exit (Invoke-AnalyzerPackageLayoutCheck -Path $Path -PackagesProps $PackagesProps)

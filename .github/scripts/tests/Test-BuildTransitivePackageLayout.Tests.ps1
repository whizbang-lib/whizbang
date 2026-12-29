# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Test-BuildTransitivePackageLayout.ps1 checks that every file a project keeps in buildTransitive is in its package
# (#3391). NuGet imports only buildTransitive/<package id>.targets or .props, so a file that is not packed, or is packed
# under another name, reaches no application and nothing else reports it.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Script = Join-Path $PSScriptRoot '..' 'Test-BuildTransitivePackageLayout.ps1'
  . $script:Script

  # A source tree and a package folder: each project's buildTransitive files, and each package's entries.
  function script:New-Layout([hashtable]$Projects, [hashtable]$Packages) {
    $base = Join-Path $TestDrive ([guid]::NewGuid().ToString('n'))
    $layout = [pscustomobject]@{ Source = Join-Path $base 'src'; Packages = Join-Path $base 'packages' }
    New-Item -ItemType Directory -Force -Path $layout.Source, $layout.Packages | Out-Null
    foreach ($project in $Projects.GetEnumerator()) {
      $folder = Join-Path $layout.Source $project.Key 'buildTransitive'
      New-Item -ItemType Directory -Force -Path $folder | Out-Null
      foreach ($file in $project.Value) { Set-Content -LiteralPath (Join-Path $folder $file) -Value '<Project />' }
    }
    foreach ($package in $Packages.GetEnumerator()) {
      $zip = [System.IO.Compression.ZipFile]::Open((Join-Path $layout.Packages $package.Key), [System.IO.Compression.ZipArchiveMode]::Create)
      try { foreach ($entry in $package.Value) { $zip.CreateEntry($entry) | Out-Null } } finally { $zip.Dispose() }
    }
    return $layout
  }
  $script:Targets = 'SoftwareExtravaganza.Whizbang.Core.targets'
}

Describe 'Invoke-BuildTransitivePackageLayoutCheck' {
  It 'passes when the package carries every file' {
    $layout = New-Layout @{ 'Whizbang.Core' = $Targets, 'roots.xml' } @{
      'SoftwareExtravaganza.Whizbang.Core.1.2.3-alpha.4.nupkg' = "buildTransitive/$Targets", 'buildTransitive/roots.xml', 'lib/net11.0/_._'
    }
    Invoke-BuildTransitivePackageLayoutCheck -Path $layout.Packages -SourceRoot $layout.Source | Should -Be 0
  }

  It 'fails when a file is not in the package, naming it' {
    $layout = New-Layout @{ 'Whizbang.Core' = $Targets } @{ 'SoftwareExtravaganza.Whizbang.Core.1.2.3.nupkg' = "build/$Targets" }
    $output = Invoke-BuildTransitivePackageLayoutCheck -Path $layout.Packages -SourceRoot $layout.Source 6>&1
    $output[-1] | Should -Be 1
    "$output" | Should -Match "does not carry buildTransitive/$([regex]::Escape($Targets))"
  }

  It 'fails when no file has the name NuGet imports' {
    $layout = New-Layout @{ 'Whizbang.Core' = 'Whizbang.Core.targets' } @{
      'SoftwareExtravaganza.Whizbang.Core.1.2.3.nupkg' = , 'buildTransitive/Whizbang.Core.targets'
    }
    $output = Invoke-BuildTransitivePackageLayoutCheck -Path $layout.Packages -SourceRoot $layout.Source 6>&1
    $output[-1] | Should -Be 1
    "$output" | Should -Match 'NuGet imports only'
  }

  It 'fails when the package is missing' {
    $layout = New-Layout @{ 'Whizbang.Core' = $Targets } @{ 'SoftwareExtravaganza.Whizbang.Core.Extra.1.2.3.nupkg' = "buildTransitive/$Targets" }
    $output = Invoke-BuildTransitivePackageLayoutCheck -Path $layout.Packages -SourceRoot $layout.Source 6>&1
    $output[-1] | Should -Be 1
    "$output" | Should -Match 'no SoftwareExtravaganza\.Whizbang\.Core package'
  }

  It 'fails when no project has a buildTransitive folder, so it cannot pass by finding nothing' {
    $layout = New-Layout @{} @{}
    Invoke-BuildTransitivePackageLayoutCheck -Path $layout.Packages -SourceRoot $layout.Source 6>$null | Should -Be 1
  }
}

Describe 'Where the check runs' {
  It 'follows the pack in <_>' -ForEach 'reusable-pack.yml', 'nuget-publish.yml' {
    $text = Get-Content -Raw -LiteralPath (Join-Path $script:Root '.github' 'workflows' $_)
    $pack = $text.IndexOf('dotnet pack --configuration Release')
    $check = $text.IndexOf('./.github/scripts/Test-BuildTransitivePackageLayout.ps1 -Path ./packages')
    $pack | Should -BeGreaterThan 0
    $check | Should -BeGreaterThan $pack
  }
}

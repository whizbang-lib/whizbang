# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Two Roslyn builds of every shipped analyzer and generator (#2989). The repository builds them against the latest
# Roslyn, which is the compiler of the SDK it builds with. A consumer on the previous SDK cannot load an analyzer built
# against a newer Roslyn than its compiler (CS8032, and the generated code is then missing), so each shipped Roslyn
# project has a baseline twin, <name>.RoslynBaseline.csproj, that builds the same source against the baseline Roslyn.
# Every package carries both, in analyzers/dotnet/roslyn<major.minor>/cs, and the SDK loads the one for its compiler
# (Test-AnalyzerPackageLayout.ps1 checks the packages). The generator test suites run their net10.0 build, which a
# release build adds, against the baseline: the .NET 10 SDK's compiler is the consumer the baseline build is for.
#
# Each test reads what MSBuild evaluates, not what a file says, and fails if the wiring it locks is dropped.

BeforeDiscovery {
  $root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
  # Every project under src/ that compiles against Roslyn and ships: derived from the project files, so a new
  # analyzer or generator project is held to the same rule. Whizbang.TestAnalyzers is repository-internal and loaded
  # only by this repository's own builds, on the latest compiler, so it has no consumer on an older SDK.
  $script:RoslynProjects = @(Get-ChildItem -Path (Join-Path $root 'src') -Filter '*.csproj' -Recurse -Depth 1 |
      Where-Object { $_.Name -notlike '*.RoslynBaseline.csproj' -and $_.BaseName -ne 'Whizbang.TestAnalyzers' } |
      Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match 'Include="Microsoft\.CodeAnalysis\.CSharp"' } |
      ForEach-Object { @{ Name = $_.BaseName; Path = $_.FullName } })
}

BeforeAll {
  $script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
  [xml]$packages = Get-Content -Raw -LiteralPath (Join-Path $script:RepoRoot 'Directory.Packages.props')
  $script:Baseline = $packages.SelectSingleNode('//WhizbangRoslynBaselineVersion').InnerText
  $script:Latest = $packages.SelectSingleNode('//WhizbangRoslynLatestVersion').InnerText

  # Evaluates a project the way the build does (no build, no restore) and returns MSBuild's JSON: Properties and Items.
  function Get-Evaluation([string]$Project, [string[]]$Properties, [string[]]$Items = @(), [string[]]$GlobalProperties = @()) {
    $arguments = @('msbuild', $Project, '-nologo') + @($Properties | ForEach-Object { "-getProperty:$_" }) +
      @($Items | ForEach-Object { "-getItem:$_" }) + @($GlobalProperties | ForEach-Object { "-p:$_" })
    $output = & dotnet @arguments 2>$null
    if ($LASTEXITCODE -ne 0) { throw "dotnet msbuild could not evaluate $Project ($LASTEXITCODE): $output" }
    return ($output -join "`n") | ConvertFrom-Json -AsHashtable
  }

  # The version of a package the evaluated project would restore: the PackageVersion that is left after conditions.
  function Get-PackageVersion($Evaluation, [string]$Id) {
    @($Evaluation.Items.PackageVersion | Where-Object { $_.Identity -eq $Id } | ForEach-Object { $_.Version })
  }

  function Get-ReferencedProject($Evaluation) {
    @($Evaluation.Items.ProjectReference | ForEach-Object { [System.IO.Path]::GetFileName($_.Identity) })
  }
}

Describe 'the Roslyn versions (#2989)' {
  It 'builds against the latest Roslyn, which is newer than the baseline' {
    [version]$script:Latest | Should -BeGreaterThan ([version]$script:Baseline)
  }

  It 'keeps the baseline at the Roslyn of the oldest SDK the packages support, .NET 10.0.100' {
    # A consumer on SDK 10.0.1xx has compiler API roslyn5.0; a baseline above it would not load there.
    $script:Baseline | Should -Be '5.0.0'
  }

  It 'keeps Microsoft.CodeAnalysis.Analyzers at or above what the latest Roslyn asks for, so restore is no downgrade' {
    $evaluation = Get-Evaluation (Join-Path $script:RepoRoot 'src/Whizbang.Generators/Whizbang.Generators.csproj') @('MSBuildProjectName') @('PackageVersion')
    [version]@(Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.Analyzers')[0] | Should -BeGreaterOrEqual ([version]'5.9.0')
  }
}

Describe 'the baseline build of <Name>' -ForEach $script:RoslynProjects {
  BeforeAll {
    $script:Twin = [System.IO.Path]::ChangeExtension($Path, '.RoslynBaseline.csproj')
  }

  It 'exists beside the project' {
    $script:Twin | Should -Exist
  }

  It 'is a second build of the same project: same assembly, its own output, intermediate and lock files' {
    $evaluation = Get-Evaluation $script:Twin @('AssemblyName', 'IsPackable', 'BaseOutputPath', 'BaseIntermediateOutputPath', 'NuGetLockFilePath', 'WhizbangRoslynBaseline', 'SonarQubeExclude', 'EmitCompilerGeneratedFiles', 'CompilerGeneratedFilesOutputPath') @('PackageVersion', 'ProjectReference', 'Compile')
    $evaluation.Properties.AssemblyName | Should -Be $Name
    $evaluation.Properties.IsPackable | Should -Be 'false'
    $evaluation.Properties.WhizbangRoslynBaseline | Should -Be 'true'
    $evaluation.Properties.BaseOutputPath | Should -Be 'bin/RoslynBaseline/'
    $evaluation.Properties.BaseIntermediateOutputPath | Should -Be 'obj/RoslynBaseline/'
    # packages.lock.json by name, so the lock file tooling (Update-DependabotLockFiles.ps1) treats it like any other.
    $evaluation.Properties.NuGetLockFilePath | Should -Be 'RoslynBaseline/packages.lock.json'
    # The same source is analyzed once, in the project itself.
    $evaluation.Properties.SonarQubeExclude | Should -Be 'true'
    $evaluation.Properties.EmitCompilerGeneratedFiles | Should -Be 'false'
    # The compiler would otherwise write into the project's own generated-file folder alongside the latest build.
    $evaluation.Properties.CompilerGeneratedFilesOutputPath | Should -Be ''
    # Nothing from the project's own bin/ or obj/ (the latest build's generated AssemblyInfo, among others).
    @($evaluation.Items.Compile | Where-Object { $_.Identity -match '^(bin|obj)[\\/]' }).Count | Should -Be 0
  }

  It 'compiles against the baseline Roslyn' {
    $evaluation = Get-Evaluation $script:Twin @('MSBuildProjectName') @('PackageVersion')
    Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.CSharp' | Should -Be @($script:Baseline)
    Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.CSharp.Workspaces' | Should -Be @($script:Baseline)
  }

  It 'references the baseline build of each project it references that has one' {
    $evaluation = Get-Evaluation $script:Twin @('MSBuildProjectName') @('ProjectReference')
    foreach ($reference in Get-ReferencedProject $evaluation) {
      $twin = $reference -replace '\.csproj$', '.RoslynBaseline.csproj'
      $hasTwin = @(Get-ChildItem -Path (Join-Path $script:RepoRoot 'src') -Filter $twin -Recurse -Depth 1).Count -gt 0
      if ($reference -like '*.RoslynBaseline.csproj') { continue }
      $hasTwin | Should -BeFalse -Because "$Name's baseline build references $reference, whose baseline build $twin exists"
    }
  }

  It 'is built with the project, which compiles against the latest Roslyn' {
    $evaluation = Get-Evaluation $Path @('MSBuildProjectName') @('PackageVersion', 'ProjectReference')
    Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.CSharp' | Should -Be @($script:Latest)
    $twin = @($evaluation.Items.ProjectReference | Where-Object { $_.Identity -like '*.RoslynBaseline.csproj' })
    $twin.Count | Should -Be 1
    [System.IO.Path]::GetFileName($twin[0].Identity) | Should -Be "$Name.RoslynBaseline.csproj"
    $twin[0].ReferenceOutputAssembly | Should -Be 'false'
    $twin[0].PrivateAssets | Should -Be 'all'
  }
}

Describe 'a project that drives the generators in process (#2989)' -ForEach @(
  @{ Project = 'tests/Whizbang.Generators.Tests/Whizbang.Generators.Tests.csproj' }
  @{ Project = 'tests/Whizbang.Generators.Component.Tests/Whizbang.Generators.Component.Tests.csproj' }
  @{ Project = 'benchmarks/Whizbang.BuildCost.Benchmarks/Whizbang.BuildCost.Benchmarks.csproj' }
) {
  BeforeAll {
    $script:File = Join-Path $script:RepoRoot $Project
  }

  It 'tests the baseline build of every generator on net10.0, under the baseline Roslyn' {
    $evaluation = Get-Evaluation $script:File @('WhizbangRoslynBaseline') @('PackageVersion', 'ProjectReference') @('TargetFramework=net10.0')
    $evaluation.Properties.WhizbangRoslynBaseline | Should -Be 'true'
    Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.CSharp' | Should -Be @($script:Baseline)
    $roslyn = @($evaluation.Items.ProjectReference | Where-Object { $_.Identity -match 'Generators' })
    $roslyn.Count | Should -BeGreaterThan 0
    foreach ($reference in $roslyn) {
      $reference.Identity | Should -BeLike '*.RoslynBaseline.csproj' -Because 'the net10.0 build loads the generators built for the .NET 10 compiler'
    }
  }

  It 'keeps every reference''s metadata when it swaps it for the baseline build' {
    $latest = Get-Evaluation $script:File @('MSBuildProjectName') @('ProjectReference') @('TargetFramework=net11.0')
    $baseline = Get-Evaluation $script:File @('MSBuildProjectName') @('ProjectReference') @('TargetFramework=net10.0')
    foreach ($reference in @($latest.Items.ProjectReference | Where-Object { $_.Identity -match 'Generators' })) {
      $name = [System.IO.Path]::GetFileNameWithoutExtension($reference.Identity)
      $twin = @($baseline.Items.ProjectReference | Where-Object { [System.IO.Path]::GetFileName($_.Identity) -eq "$name.RoslynBaseline.csproj" })
      $twin.Count | Should -Be 1 -Because "$name is swapped for its baseline build, once"
      foreach ($metadata in 'Aliases', 'ReferenceOutputAssembly', 'OutputItemType') {
        $twin[0][$metadata] | Should -Be $reference[$metadata] -Because "$name keeps its $metadata"
      }
    }
  }

  It 'tests the latest build on net11.0, the development framework' {
    $evaluation = Get-Evaluation $script:File @('WhizbangRoslynBaseline') @('PackageVersion', 'ProjectReference') @('TargetFramework=net11.0')
    $evaluation.Properties.WhizbangRoslynBaseline | Should -Be ''
    Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.CSharp' | Should -Be @($script:Latest)
    @($evaluation.Items.ProjectReference | Where-Object { $_.Identity -like '*.RoslynBaseline.csproj' }).Count | Should -Be 0
  }
}

Describe 'a project that does not ask for the baseline (#2989)' {
  It 'compiles against the latest Roslyn on every framework' {
    $project = Join-Path $script:RepoRoot 'tests/Whizbang.TestAnalyzers.Tests/Whizbang.TestAnalyzers.Tests.csproj'
    $evaluation = Get-Evaluation $project @('WhizbangRoslynBaseline') @('PackageVersion') @('TargetFramework=net10.0')
    $evaluation.Properties.WhizbangRoslynBaseline | Should -Be ''
    Get-PackageVersion $evaluation 'Microsoft.CodeAnalysis.CSharp' | Should -Be @($script:Latest)
  }
}

Describe 'the package of each generator (#2989)' {
  It 'packs both builds, each into the analyzer folder of its Roslyn' {
    # The folders the packages carry are checked in the packages themselves (Test-AnalyzerPackageLayout.ps1, run by
    # verify-packages on every pack); this checks the one target that puts them there is wired to every generator.
    $evaluation = Get-Evaluation (Join-Path $script:RepoRoot 'src/Whizbang.Generators/Whizbang.Generators.csproj') @('TargetsForTfmSpecificContentInPackage', 'WhizbangRoslynBaselineApiVersion', 'WhizbangRoslynLatestApiVersion')
    $evaluation.Properties.TargetsForTfmSpecificContentInPackage | Should -Match 'PackAnalyzerDll;.*WhizbangPackRoslynBuilds'
    $evaluation.Properties.WhizbangRoslynBaselineApiVersion | Should -Be ([version]$script:Baseline).ToString(2)
    $evaluation.Properties.WhizbangRoslynLatestApiVersion | Should -Be ([version]$script:Latest).ToString(2)
  }
}

# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# upstream-workaround: dotnet/runtime#137356
#
# SoftwareExtravaganza.Whizbang.Core ships buildTransitive targets that turn the JIT's quick first compile off for a
# net11.0 application whose SDK bundles a .NET runtime without the fix for dotnet/runtime#137356 (#3391). These evaluate
# a probe project with MSBuild, the targets imported from the project's obj folder at the point NuGet imports a package's
# targets (where the bundled runtime version is known), and read back the runtime option the SDK writes into
# runtimeconfig.json. The bundled version is given on the command line, so every case runs on any SDK.

BeforeAll {
  $script:Core = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..' 'src' 'Whizbang.Core')).Path
  $script:Targets = Join-Path $Core 'buildTransitive' 'SoftwareExtravaganza.Whizbang.Core.targets'

  # The value of System.Runtime.TieredCompilation.QuickJit the build would write; null when it writes none.
  function script:Get-QuickJitOption {
    param([string]$Framework, [string]$Bundled, [string]$ProjectProperties = '')
    $dir = Join-Path $TestDrive ([guid]::NewGuid().ToString('n'))
    New-Item -ItemType Directory -Path (Join-Path $dir 'obj') -Force | Out-Null
    Copy-Item -LiteralPath $script:Targets -Destination (Join-Path $dir 'obj' 'probe.csproj.whizbang.targets')
    Set-Content -LiteralPath (Join-Path $dir 'probe.csproj') -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>$Framework</TargetFramework>
    <OutputType>Exe</OutputType>
    $ProjectProperties
  </PropertyGroup>
</Project>
"@
    $output = & dotnet msbuild (Join-Path $dir 'probe.csproj') -nologo '-getItem:RuntimeHostConfigurationOption' `
      "-p:BundledNETCoreAppPackageVersion=$Bundled" 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "dotnet msbuild failed (exit $LASTEXITCODE): $output" }
    $options = @(($output | ConvertFrom-Json).Items.RuntimeHostConfigurationOption |
        Where-Object { $_.Identity -eq 'System.Runtime.TieredCompilation.QuickJit' })
    if ($options.Count -eq 0) { return $null }
    return $options[0].Value
  }
}

Describe 'The quick JIT guard the Core package ships' {
  It 'turns the quick compile off for net11.0 built with an SDK that bundles <Bundled>' -ForEach @(
    @{ Bundled = '11.0.0' }
    @{ Bundled = '11.0.1' }
    @{ Bundled = '11.0.0-rc.3.26522.148' }
    @{ Bundled = '11.0.1-servicing.26601.4' }
  ) {
    Get-QuickJitOption 'net11.0' $Bundled | Should -Be 'false'
  }

  It 'does nothing for net11.0 built with an SDK that bundles <Bundled>, which has the fix' -ForEach @(
    @{ Bundled = '11.0.2' }
    @{ Bundled = '11.0.2-servicing.26610.2' }
    @{ Bundled = '11.0.10' }
  ) {
    Get-QuickJitOption 'net11.0' $Bundled | Should -BeNullOrEmpty
  }

  It 'does nothing for <Framework>, whatever the SDK bundles' -ForEach @(
    @{ Framework = 'net10.0'; Bundled = '11.0.0' }
    @{ Framework = 'net10.0'; Bundled = '10.0.13' }
    @{ Framework = 'net12.0'; Bundled = '12.0.0-preview.1.27101.1' }
  ) {
    Get-QuickJitOption $Framework $Bundled | Should -BeNullOrEmpty
  }

  It 'applies to a platform-specific net11.0 framework too' {
    Get-QuickJitOption 'net11.0-windows' '11.0.1' | Should -Be 'false'
  }

  It 'keeps the value the application sets itself: <Value>' -ForEach @(@{ Value = 'true' }, @{ Value = 'false' }) {
    Get-QuickJitOption 'net11.0' '11.0.1' "<TieredCompilationQuickJit>$Value</TieredCompilationQuickJit>" | Should -Be $Value
  }

  It 'does nothing when the application opts out' {
    Get-QuickJitOption 'net11.0' '11.0.1' '<WhizbangDisableQuickJitOnAffectedRuntimes>false</WhizbangDisableQuickJitOnAffectedRuntimes>' |
      Should -BeNullOrEmpty
  }

  It 'does nothing for a native AOT application, which has no JIT' {
    Get-QuickJitOption 'net11.0' '11.0.1' '<PublishAot>true</PublishAot>' | Should -BeNullOrEmpty
  }

  It 'does nothing, without an error, when the bundled runtime version is not known' {
    Get-QuickJitOption 'net11.0' '' | Should -BeNullOrEmpty
  }

  It 'gives the library its cutoff, so the startup warning and the build setting cannot disagree' {
    $cutoff = (& dotnet msbuild (Join-Path $script:Core 'Whizbang.Core.csproj') -nologo '-p:TargetFramework=net11.0' `
        '-getProperty:_WhizbangQuickJitFixedRuntimeVersion' | Out-String).Trim()
    $LASTEXITCODE | Should -Be 0
    $cutoff | Should -Be ([xml](Get-Content -Raw -LiteralPath $script:Targets)).SelectSingleNode('//_WhizbangQuickJitFixedRuntimeVersion').InnerText
  }
}

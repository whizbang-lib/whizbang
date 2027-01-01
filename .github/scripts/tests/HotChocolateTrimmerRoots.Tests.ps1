# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# SoftwareExtravaganza.Whizbang.Transports.HotChocolate ships buildTransitive targets that root the HotChocolate and
# GreenDonut assemblies a schema needs for a trimmed or native AOT publish (#3142), a workaround for
# ChilliCream/graphql-platform#10566. These evaluate a probe project that imports the targets as NuGet would and read
# back the TrimmerRootDescriptor items MSBuild ends with, so a change that stops adding them, adds them to a build that
# trims nothing, or ignores the opt-out fails here. The end-to-end proof (a packed consumer published with native AOT)
# is the consumer check in the native AOT GraphQL job.

BeforeAll {
  $script:Targets = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..' 'src' 'Whizbang.Transports.HotChocolate' 'buildTransitive' 'SoftwareExtravaganza.Whizbang.Transports.HotChocolate.targets')).Path

  # A minimal assembly named $Name, as the compiler would write it, for the probe to reference.
  function New-TestAssembly([string]$Name) {
    $metadata = [System.Reflection.Metadata.Ecma335.MetadataBuilder]::new()
    $none = [System.Reflection.Metadata.StringHandle]::new()
    $noBlob = [System.Reflection.Metadata.BlobHandle]::new()
    $metadata.AddModule(0, $metadata.GetOrAddString("$Name.dll"), $metadata.GetOrAddGuid([guid]::NewGuid()),
      [System.Reflection.Metadata.GuidHandle]::new(), [System.Reflection.Metadata.GuidHandle]::new()) | Out-Null
    $metadata.AddAssembly($metadata.GetOrAddString($Name), [version]'1.0.0.0', $none, $noBlob, 0,
      [System.Reflection.AssemblyHashAlgorithm]::None) | Out-Null
    $metadata.AddTypeDefinition(0, $none, $metadata.GetOrAddString('<Module>'), [System.Reflection.Metadata.EntityHandle]::new(),
      [System.Reflection.Metadata.Ecma335.MetadataTokens]::FieldDefinitionHandle(1),
      [System.Reflection.Metadata.Ecma335.MetadataTokens]::MethodDefinitionHandle(1)) | Out-Null
    $pe = [System.Reflection.PortableExecutable.ManagedPEBuilder]::new(
      [System.Reflection.PortableExecutable.PEHeaderBuilder]::CreateLibraryHeader(),
      [System.Reflection.Metadata.Ecma335.MetadataRootBuilder]::new($metadata),
      [System.Reflection.Metadata.BlobBuilder]::new())
    $blob = [System.Reflection.Metadata.BlobBuilder]::new()
    $pe.Serialize($blob) | Out-Null
    return , $blob.ToArray()
  }

  # The file names of the $Item items (TrimmerRootDescriptor by default) a probe project ends with, after $Target when one
  # is given.
  function Get-RootDescriptor([hashtable]$Properties = @{}, [string]$Target = '', [switch]$ReferenceAspNetCorePipeline,
      [string]$Item = 'TrimmerRootDescriptor') {
    $dir = Join-Path ([System.IO.Path]::GetTempPath()) ("hc-roots-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $dir | Out-Null
    try {
      $reference = ''
      if ($ReferenceAspNetCorePipeline) {
        [System.IO.File]::WriteAllBytes((Join-Path $dir 'HotChocolate.AspNetCore.Pipeline.dll'), (New-TestAssembly 'HotChocolate.AspNetCore.Pipeline'))
        $reference = '<ItemGroup><Reference Include="HotChocolate.AspNetCore.Pipeline"><HintPath>HotChocolate.AspNetCore.Pipeline.dll</HintPath></Reference></ItemGroup>'
      }
      Set-Content -LiteralPath (Join-Path $dir 'probe.csproj') -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <AssemblyName>ProbeApp</AssemblyName>
  </PropertyGroup>
  $reference
  <Import Project="$script:Targets" />
</Project>
"@
      $arguments = @('msbuild', (Join-Path $dir 'probe.csproj'), '-nologo', "-getItem:$Item")
      if ($Target) { $arguments += @('-restore', "-t:$Target") }
      foreach ($property in $Properties.GetEnumerator()) { $arguments += "-p:$($property.Key)=$($property.Value)" }
      $output = & dotnet @arguments 2>&1 | Out-String
      if ($LASTEXITCODE -ne 0) { throw "dotnet msbuild failed (exit $LASTEXITCODE): $output" }
      $items = ($output | ConvertFrom-Json).Items.$Item
      return @($items | ForEach-Object { Split-Path -Leaf $_.Identity })
    } finally {
      Remove-Item -Recurse -Force -LiteralPath $dir -ErrorAction SilentlyContinue
    }
  }
}

Describe 'The HotChocolate trimming roots the transport package ships' {
  It 'roots the HotChocolate assemblies for a native AOT publish' {
    Get-RootDescriptor @{ PublishAot = 'true' } | Should -Contain 'Whizbang.Transports.HotChocolate.ILLink.xml'
  }

  It 'roots them for a trimmed publish' {
    Get-RootDescriptor @{ PublishTrimmed = 'true' } | Should -Contain 'Whizbang.Transports.HotChocolate.ILLink.xml'
  }

  It 'roots nothing in a build that trims nothing' {
    Get-RootDescriptor | Should -BeNullOrEmpty
  }

  It 'roots nothing when the application opts out' {
    Get-RootDescriptor @{ PublishAot = 'true'; WhizbangRootHotChocolateAssemblies = 'false' } | Should -BeNullOrEmpty
  }

  It 'roots the application''s own assembly, whose GraphQL types HotChocolate reads by reflection' {
    Get-RootDescriptor @{ PublishAot = 'true' } -Item 'TrimmerRootAssembly' | Should -Contain 'ProbeApp'
  }

  It 'leaves the application''s assembly alone when the application opts out of that root, or of all of them' {
    Get-RootDescriptor @{ PublishAot = 'true'; WhizbangRootApplicationAssembly = 'false' } -Item 'TrimmerRootAssembly' | Should -Not -Contain 'ProbeApp'
    Get-RootDescriptor @{ PublishAot = 'true'; WhizbangRootHotChocolateAssemblies = 'false' } -Item 'TrimmerRootAssembly' | Should -Not -Contain 'ProbeApp'
    Get-RootDescriptor -Item 'TrimmerRootAssembly' | Should -Not -Contain 'ProbeApp'
  }

  It 'roots the ASP.NET Core pipeline only when the publish resolves it' {
    $without = Get-RootDescriptor @{ PublishAot = 'true' } -Target 'WhizbangRootHotChocolateAspNetCore'
    $with = Get-RootDescriptor @{ PublishAot = 'true' } -Target 'WhizbangRootHotChocolateAspNetCore' -ReferenceAspNetCorePipeline

    $without | Should -Not -Contain 'Whizbang.Transports.HotChocolate.AspNetCore.ILLink.xml'
    $with | Should -Contain 'Whizbang.Transports.HotChocolate.AspNetCore.ILLink.xml'
    $with | Should -Contain 'Whizbang.Transports.HotChocolate.ILLink.xml'
  }

  It 'names, in every file, the upstream issue it works around and that it roots whole assemblies' {
    $folder = Split-Path -Parent $script:Targets
    foreach ($file in Get-ChildItem -LiteralPath $folder -File) {
      $text = Get-Content -Raw -LiteralPath $file.FullName
      $text | Should -Match 'upstream-workaround: ChilliCream/graphql-platform#10566' -Because $file.Name
      $text | Should -Match 'https://github\.com/ChilliCream/graphql-platform/issues/10566' -Because $file.Name
      $text | Should -Match '(?i)whole' -Because "$($file.Name) says it roots whole assemblies"
      $text | Should -Match '(?i)bigger' -Because "$($file.Name) says the native binary grows"
    }
  }

  It 'packs every file into buildTransitive' {
    $project = Get-Content -Raw -LiteralPath (Join-Path (Split-Path -Parent (Split-Path -Parent $script:Targets)) 'Whizbang.Transports.HotChocolate.csproj')
    foreach ($file in Get-ChildItem -LiteralPath (Split-Path -Parent $script:Targets) -File) {
      $project | Should -Match ([regex]::Escape("PackagePath=`"buildTransitive\$($file.Name)`"")) -Because $file.Name
    }
  }
}

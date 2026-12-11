# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Test-AnalyzerPackageLayout.ps1 checks every packed .nupkg for the two Roslyn builds of its analyzers (#2989): each in
# analyzers/dotnet/roslyn<major.minor>/cs for the baseline and the latest Roslyn, the same files in both, and each
# assembly built against the Roslyn its folder names. verify-packages runs it on every pack and publish, so a change
# that drops a build, packs one into the wrong folder or packs the latest build twice fails there.

BeforeAll {
  $script:Script = Join-Path $PSScriptRoot '..' 'Test-AnalyzerPackageLayout.ps1'
  . $script:Script

  $script:Expected = [pscustomobject]@{ Baseline = '5.0'; Latest = '5.12' }

  # A minimal assembly that references the given assemblies, as the compiler would write it.
  function New-TestAssembly([string]$Name, [hashtable]$References = @{}) {
    $metadata = [System.Reflection.Metadata.Ecma335.MetadataBuilder]::new()
    $none = [System.Reflection.Metadata.StringHandle]::new()
    $noBlob = [System.Reflection.Metadata.BlobHandle]::new()
    $metadata.AddModule(0, $metadata.GetOrAddString("$Name.dll"), $metadata.GetOrAddGuid([guid]::NewGuid()),
      [System.Reflection.Metadata.GuidHandle]::new(), [System.Reflection.Metadata.GuidHandle]::new()) | Out-Null
    $metadata.AddAssembly($metadata.GetOrAddString($Name), [version]'1.0.0.0', $none, $noBlob, 0,
      [System.Reflection.AssemblyHashAlgorithm]::None) | Out-Null
    foreach ($reference in $References.GetEnumerator()) {
      $metadata.AddAssemblyReference($metadata.GetOrAddString($reference.Key), [version]$reference.Value, $none, $noBlob, 0, $noBlob) | Out-Null
    }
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

  function New-Roslyn([string]$Version) {
    @{ 'Microsoft.CodeAnalysis' = "$Version.0.0"; 'Microsoft.CodeAnalysis.CSharp' = "$Version.0.0"; 'netstandard' = '2.0.0.0' }
  }

  # A package's analyzer entries, as path -> bytes: both builds of one generator, each against its folder's Roslyn.
  function New-GeneratorEntries([string[]]$Assemblies = @('Whizbang.Generators')) {
    $entries = [ordered]@{ 'lib/netstandard2.0/_._' = [byte[]]@() }
    foreach ($folder in '5.0', '5.12') {
      foreach ($assembly in $Assemblies) {
        $entries["analyzers/dotnet/roslyn$folder/cs/$assembly.dll"] = New-TestAssembly $assembly (New-Roslyn $folder)
      }
    }
    return $entries
  }

  function New-Package([string]$Directory, [string]$FileName, [System.Collections.IDictionary]$Entries) {
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    $path = Join-Path $Directory $FileName
    $zip = [System.IO.Compression.ZipFile]::Open($path, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
      foreach ($entry in $Entries.GetEnumerator()) {
        $stream = $zip.CreateEntry($entry.Key).Open()
        try { $stream.Write($entry.Value, 0, $entry.Value.Length) } finally { $stream.Dispose() }
      }
    } finally { $zip.Dispose() }
    return $path
  }
}

Describe 'Get-RoslynApiVersion' {
  It 'reads the baseline and latest Roslyn from Directory.Packages.props, as the folder names the SDK matches' {
    $props = Join-Path $TestDrive 'Directory.Packages.props'
    Set-Content -LiteralPath $props -Value @'
<Project>
  <PropertyGroup>
    <WhizbangRoslynBaselineVersion>5.0.0</WhizbangRoslynBaselineVersion>
    <WhizbangRoslynLatestVersion>5.12.0</WhizbangRoslynLatestVersion>
  </PropertyGroup>
</Project>
'@
    $versions = Get-RoslynApiVersion -PackagesProps $props
    $versions.Baseline | Should -Be '5.0'
    $versions.Latest | Should -Be '5.12'
  }

  It 'fails when either version is missing, rather than check against nothing' {
    $props = Join-Path $TestDrive 'Empty.props'
    Set-Content -LiteralPath $props -Value '<Project><PropertyGroup><WhizbangRoslynLatestVersion>5.12.0</WhizbangRoslynLatestVersion></PropertyGroup></Project>'
    { Get-RoslynApiVersion -PackagesProps $props } | Should -Throw '*WhizbangRoslynBaselineVersion*'
  }

  It 'reads the repository''s own file by default' {
    (Get-RoslynApiVersion).Latest | Should -Match '^\d+\.\d+$'
  }
}

Describe 'Get-RoslynReference' {
  It 'lists the Microsoft.CodeAnalysis assemblies an assembly references, with their versions' {
    $references = @(Get-RoslynReference -Bytes (New-TestAssembly 'A' (New-Roslyn '5.12')))
    @($references.Name | Sort-Object) | Should -Be @('Microsoft.CodeAnalysis', 'Microsoft.CodeAnalysis.CSharp')
    @($references.Version | Select-Object -Unique) | Should -Be @('5.12')
  }

  It 'lists nothing for an assembly that references no Roslyn' {
    @(Get-RoslynReference -Bytes (New-TestAssembly 'B' @{ 'netstandard' = '2.0.0.0' })).Count | Should -Be 0
  }
}

Describe 'Test-AnalyzerPackage' {
  It 'passes a generator package that carries both builds, each against its own Roslyn' {
    @(Test-AnalyzerPackage -Id 'SoftwareExtravaganza.Whizbang.Generators' -Entries (New-GeneratorEntries @('Whizbang.Generators', 'Whizbang.Generators.CodeFixes')) -Expected $script:Expected).Count |
      Should -Be 0
  }

  It 'passes a package with no analyzers that is not a generator package' {
    @(Test-AnalyzerPackage -Id 'SoftwareExtravaganza.Whizbang.Core' -Entries @{ 'lib/net10.0/Whizbang.Core.dll' = [byte[]]@(1) } -Expected $script:Expected).Count |
      Should -Be 0
  }

  It 'fails a generator package that carries no analyzers at all' {
    Test-AnalyzerPackage -Id 'SoftwareExtravaganza.Whizbang.Sagas.Generators' -Entries @{ 'lib/netstandard2.0/_._' = [byte[]]@() } -Expected $script:Expected |
      Should -Match 'Sagas\.Generators.*no analyzers'
  }

  It 'fails an analyzer outside a Roslyn-versioned folder, which every compiler would load beside the versioned one' {
    $entries = New-GeneratorEntries
    $entries['analyzers/dotnet/cs/Whizbang.Generators.dll'] = New-TestAssembly 'Whizbang.Generators' (New-Roslyn '5.12')
    Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected |
      Should -Match 'analyzers/dotnet/cs/Whizbang\.Generators\.dll.*roslyn'
  }

  It 'fails a package missing the baseline build' {
    $entries = New-GeneratorEntries
    $entries.Remove('analyzers/dotnet/roslyn5.0/cs/Whizbang.Generators.dll')
    Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected |
      Should -Match 'no roslyn5\.0 build'
  }

  It 'fails a package missing the latest build' {
    $entries = New-GeneratorEntries
    $entries.Remove('analyzers/dotnet/roslyn5.12/cs/Whizbang.Generators.dll')
    Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected |
      Should -Match 'no roslyn5\.12 build'
  }

  It 'fails a build for a Roslyn the repository does not build against' {
    $entries = New-GeneratorEntries
    $entries['analyzers/dotnet/roslyn4.8/cs/Whizbang.Generators.dll'] = New-TestAssembly 'Whizbang.Generators' (New-Roslyn '4.8')
    Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected |
      Should -Match 'roslyn4\.8.*neither'
  }

  It 'fails a file that one build carries and the other does not' {
    $entries = New-GeneratorEntries
    $entries['analyzers/dotnet/roslyn5.12/cs/Whizbang.Generators.CodeFixes.dll'] = New-TestAssembly 'Whizbang.Generators.CodeFixes' (New-Roslyn '5.12')
    Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected |
      Should -Match 'Whizbang\.Generators\.CodeFixes\.dll.*roslyn5\.12.*not.*roslyn5\.0'
  }

  It 'fails an assembly built against a Roslyn other than its folder''s: the latest build packed as the baseline' {
    $entries = New-GeneratorEntries
    $entries['analyzers/dotnet/roslyn5.0/cs/Whizbang.Generators.dll'] = New-TestAssembly 'Whizbang.Generators' (New-Roslyn '5.12')
    Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected |
      Should -Match 'roslyn5\.0/cs/Whizbang\.Generators\.dll.*Microsoft\.CodeAnalysis(\.CSharp)? 5\.12'
  }

  It 'ignores a file that is not an assembly when it reads references' {
    $entries = New-GeneratorEntries
    foreach ($folder in '5.0', '5.12') { $entries["analyzers/dotnet/roslyn$folder/cs/README.txt"] = [byte[]][char[]]'text' }
    @(Test-AnalyzerPackage -Id 'P.Generators' -Entries $entries -Expected $script:Expected).Count | Should -Be 0
  }
}

Describe 'Invoke-AnalyzerPackageLayoutCheck' {
  BeforeAll {
    $script:Props = Join-Path $PSScriptRoot '..' '..' '..' 'Directory.Packages.props'
  }

  It 'passes a directory of well-formed packages' {
    $dir = Join-Path $TestDrive 'good'
    New-Package $dir 'SoftwareExtravaganza.Whizbang.Generators.1.0.0.nupkg' (New-GeneratorEntries) | Out-Null
    New-Package $dir 'SoftwareExtravaganza.Whizbang.Core.1.0.0.nupkg' @{ 'lib/net10.0/Whizbang.Core.dll' = [byte[]]@(1) } | Out-Null
    $output = Invoke-AnalyzerPackageLayoutCheck -Path $dir -PackagesProps $script:Props 6>&1
    $output[-1] | Should -Be 0
    ($output -join "`n") | Should -Match '2 packages checked'
  }

  It 'fails, with an annotation per problem, when a package is wrong' {
    $dir = Join-Path $TestDrive 'bad'
    $entries = New-GeneratorEntries
    $entries.Remove('analyzers/dotnet/roslyn5.0/cs/Whizbang.Generators.dll')
    New-Package $dir 'SoftwareExtravaganza.Whizbang.Generators.1.0.0-alpha.1.nupkg' $entries | Out-Null
    $output = Invoke-AnalyzerPackageLayoutCheck -Path $dir -PackagesProps $script:Props 6>&1
    $output[-1] | Should -Be 1
    ($output -join "`n") | Should -Match '::error::SoftwareExtravaganza\.Whizbang\.Generators .*no roslyn5\.0 build'
  }

  It 'fails a directory with no packages, which would otherwise check nothing' {
    $dir = Join-Path $TestDrive 'empty'
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    (Invoke-AnalyzerPackageLayoutCheck -Path $dir -PackagesProps $script:Props 6>&1)[-1] | Should -Be 1
  }
}

Describe 'the script' {
  It 'exits with the check''s result' {
    $dir = Join-Path $TestDrive 'script'
    New-Package $dir 'SoftwareExtravaganza.Whizbang.Sagas.Generators.1.0.0.nupkg' @{ 'lib/netstandard2.0/_._' = [byte[]]@() } | Out-Null
    $output = & pwsh -NoProfile -File $script:Script -Path $dir 2>&1
    $LASTEXITCODE | Should -Be 1
    ($output -join "`n") | Should -Match 'carries no analyzers'
  }
}

Describe 'Get-PackageId' {
  It 'reads the id from a file name with a release or a prerelease version' {
    Get-PackageId 'SoftwareExtravaganza.Whizbang.Generators.0.4522.0.nupkg' | Should -Be 'SoftwareExtravaganza.Whizbang.Generators'
    Get-PackageId 'SoftwareExtravaganza.Whizbang.Generators.0.4522.0-alpha.9999.nupkg' | Should -Be 'SoftwareExtravaganza.Whizbang.Generators'
  }
}

Describe 'verify-packages' {
  It 'runs the layout check on every pack and publish path' {
    $action = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..' '..' 'actions' 'verify-packages' 'action.yml')
    $action | Should -Match 'Test-AnalyzerPackageLayout\.ps1" -Path "\$PKG_DIR"'
  }
}

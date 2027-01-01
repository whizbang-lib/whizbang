# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Test · Native AOT runs only when a change reaches a path the native AOT host's build or run reads
# (.github/native-aot-paths.txt), and the gate counts its skip as a pass otherwise. A path missing from the list skips
# the host on a change that breaks it, so the list fails toward running: an unknown diff counts as touched, every root
# file counts, and the files the test project compiles from elsewhere are found from its project file, not by hand.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  . (Join-Path -Path $PSScriptRoot -ChildPath '..' -AdditionalChildPath 'Test-DiffTouchesPathList.ps1') -Base x -Head y -List x
  $script:ListPath = Join-Path $Root '.github' 'native-aot-paths.txt'
  $script:Patterns = Get-PathListPattern -Path $ListPath
  function Test-Listed([string]$path) { return [bool](Select-PathListMatch -File @($path) -Pattern $script:Patterns) }
}

Describe 'Select-PathListMatch' {
  It 'returns the files any pattern matches, and only those' {
    $patterns = @(ConvertTo-GlobRegex 'src/**'; ConvertTo-GlobRegex '*.props')
    Select-PathListMatch -File @('src/a/b.cs', 'docs/x.md', 'Directory.Build.props', 'tests/Directory.Build.props') -Pattern $patterns |
      Should -Be @('src/a/b.cs', 'Directory.Build.props')
  }

  It 'returns nothing for no files' {
    @(Select-PathListMatch -File @() -Pattern @(ConvertTo-GlobRegex 'src/**')).Count | Should -Be 0
  }
}

Describe 'Get-PathListPattern' {
  It 'skips blank lines and comments' {
    $file = Join-Path $TestDrive 'list.txt'
    Set-Content -LiteralPath $file -Value @('# a comment', '', '  src/**  ', '# another')
    $patterns = @(Get-PathListPattern -Path $file)
    $patterns.Count | Should -Be 1
    $patterns[0].IsMatch('src/a.cs') | Should -BeTrue
  }
}

Describe 'Test-DiffTouchesPathList' {
  BeforeEach {
    $script:ListFile = Join-Path $TestDrive 'list.txt'
    Set-Content -LiteralPath $ListFile -Value 'src/**'
  }

  It 'answers touched when a differing file matches the list' {
    Mock Get-DiffFile { @('docs/a.md', 'src/Core/A.cs') }
    $r = Test-DiffTouchesPathList -Base b -Head h -List $ListFile
    $r.Touched | Should -BeTrue
    $r.Reason | Should -Match 'src/Core/A.cs'
  }

  It 'answers untouched when no differing file matches the list' {
    Mock Get-DiffFile { @('docs/a.md', 'samples/x.cs') }
    $r = Test-DiffTouchesPathList -Base b -Head h -List $ListFile
    $r.Touched | Should -BeFalse
  }

  It 'answers untouched when no file differs' {
    Mock Get-DiffFile { , @() }
    (Test-DiffTouchesPathList -Base b -Head h -List $ListFile).Touched | Should -BeFalse
  }

  It 'answers touched when the difference cannot be established, failing toward running' {
    Mock Get-DiffFile { $null }
    $r = Test-DiffTouchesPathList -Base b -Head h -List $ListFile
    $r.Touched | Should -BeTrue
    $r.Reason | Should -Match 'cannot compare'
  }

  It 'answers touched when 300 or more files differ, more than the compare API lists' {
    Mock Get-DiffFile { @(1..300 | ForEach-Object { "docs/$_.md" }) }
    (Test-DiffTouchesPathList -Base b -Head h -List $ListFile).Touched | Should -BeTrue
  }

  It 'shows at most 20 matching files' {
    Mock Get-DiffFile { @(1..25 | ForEach-Object { "src/$_.cs" }) }
    (Test-DiffTouchesPathList -Base b -Head h -List $ListFile).Reason | Should -Match '\.\.\.$'
  }
}

Describe 'Get-DiffFile' {
  It 'returns the file names the compare API lists' {
    Mock Invoke-CompareApi { '{"files":[{"filename":"src/a.cs"},{"filename":"docs/b.md"}]}' }
    $files = Get-DiffFile -Base b -Head h
    $files | Should -Be @('src/a.cs', 'docs/b.md')
  }

  It 'returns an empty list when the compare lists no files' {
    Mock Invoke-CompareApi { '{"files":[]}' }
    $files = Get-DiffFile -Base b -Head h
    $null -eq $files | Should -BeFalse
    @($files).Count | Should -Be 0
  }

  It 'returns null when the compare API call fails' {
    Mock Invoke-CompareApi { $null }
    Get-DiffFile -Base b -Head h | Should -BeNullOrEmpty
  }
}

# The script as ci.yml runs it, against a stand-in gh on PATH: its exit code is the whole interface.
Describe 'Test-DiffTouchesPathList.ps1 run as a script' -Skip:$IsWindows {
  BeforeAll {
    $script:Script = Join-Path $Root '.github' 'scripts' 'Test-DiffTouchesPathList.ps1'
    $script:Bin = Join-Path $TestDrive 'bin'
    New-Item -ItemType Directory -Force -Path $Bin | Out-Null
    $script:ListFile = Join-Path $TestDrive 'list.txt'
    Set-Content -LiteralPath $ListFile -Value 'src/**'
    function script:Set-FakeGh([string]$Body, [int]$Exit = 0) {
      $gh = Join-Path $Bin 'gh'
      Set-Content -LiteralPath $gh -Value "#!/bin/sh`ncat <<'JSON'`n$Body`nJSON`nexit $Exit"
      chmod +x $gh
    }
    function script:Invoke-Script {
      $saved = $env:PATH
      $env:PATH = "$Bin$([System.IO.Path]::PathSeparator)$saved"
      try { $out = & pwsh -NoProfile -File $Script -Base b -Head h -List $ListFile; return [pscustomobject]@{ Exit = $LASTEXITCODE; Out = ($out -join ' ') } }
      finally { $env:PATH = $saved }
    }
  }

  It 'exits 0 when a differing file matches' {
    Set-FakeGh '{"files":[{"filename":"src/a.cs"}]}'
    $r = Invoke-Script
    $r.Exit | Should -Be 0
    $r.Out | Should -Match 'touched: src/a.cs'
  }

  It 'exits 1 when no differing file matches' {
    Set-FakeGh '{"files":[{"filename":"docs/a.md"}]}'
    (Invoke-Script).Exit | Should -Be 1
  }

  It 'exits 0 when the compare API call fails' {
    Set-FakeGh '' 1
    $r = Invoke-Script
    $r.Exit | Should -Be 0
    $r.Out | Should -Match 'cannot compare'
  }
}

Describe '.github/native-aot-paths.txt' {
  It 'matches <path>' -ForEach @(
      @{ path = 'src/Whizbang.Core/Dispatcher.cs' }, @{ path = 'src/Whizbang.Generators/Whizbang.Generators.csproj' },
      @{ path = 'tests/Whizbang.NativeAot.Integration.Tests/Program.cs' }, @{ path = 'tests/Directory.Build.props' },
      @{ path = 'tests/DefaultTestTimeout.cs' },
      # every root file: the build reads most of them (props, targets, rsp, banned-symbol lists, editorconfig,
      # global.json, nuget.config, the signing key), and a new one should run the host rather than be missed
      @{ path = 'Directory.Build.props' }, @{ path = 'Directory.Build.targets' }, @{ path = 'Directory.Build.rsp' },
      @{ path = 'Directory.Packages.props' }, @{ path = 'global.json' }, @{ path = 'nuget.config' },
      @{ path = 'BannedSymbols.txt' }, @{ path = '.editorconfig' }, @{ path = 'whizbang.snk' },
      @{ path = '.config/dotnet-tools.json' },
      # the pipeline that runs it
      @{ path = '.github/workflows/ci.yml' }, @{ path = '.github/actions/setup-dotnet-retry/action.yml' },
      @{ path = '.github/actions/use-ci-image-mirror/action.yml' }, @{ path = '.github/ci-images.txt' },
      @{ path = '.github/native-aot-paths.txt' }, @{ path = '.github/scripts/Test-DiffTouchesPathList.ps1' },
      @{ path = '.github/scripts/Test-InertDiff.ps1' }, @{ path = '.github/scripts/Test-CiImagePulls.ps1' }) {
    Test-Listed $path | Should -BeTrue
  }

  It 'does not match <path>, which the host never reads' -ForEach @(
      @{ path = 'samples/ECommerce/ECommerce.BFF.API/Program.cs' }, @{ path = 'tests/Whizbang.Core.Tests/DispatcherTests.cs' },
      @{ path = 'benchmarks/Whizbang.Benchmarks/Program.cs' }, @{ path = 'scripts/Run-Tests.ps1' },
      @{ path = '.github/workflows/samples-aot.yml' }, @{ path = '.github/scripts/Publish-SamplesAot.ps1' }) {
    Test-Listed $path | Should -BeFalse
  }

  It 'matches every file the test project compiles or references from outside its own folder' {
    $projectDir = Join-Path $Root 'tests' 'Whizbang.NativeAot.Integration.Tests'
    $includes = @(Select-Xml -Path (Join-Path $projectDir 'Whizbang.NativeAot.Integration.Tests.csproj') -XPath '//Compile[@Include] | //ProjectReference[@Include]' |
        ForEach-Object { $_.Node.GetAttribute('Include') } | Where-Object { $_.StartsWith('..') })
    $outside = @($includes | ForEach-Object { [System.IO.Path]::GetRelativePath($Root, [System.IO.Path]::GetFullPath((Join-Path $projectDir $_))) -replace '\\', '/' })
    $outside.Count | Should -BeGreaterThan 1 -Because 'the project references the library and compiles a shared file; finding none means this read is wrong'
    @($outside | Where-Object { -not (Test-Listed $_) }) | Should -BeNullOrEmpty -Because 'a change to a file the host compiles must run it'
  }

  It 'has no pattern that matches no tracked file (a typo would silently skip the host)' {
    $files = @(git -C $Root ls-files)
    $files.Count | Should -BeGreaterThan 1000 -Because 'the job needs a full checkout for this test to mean anything'
    $lines = @(Get-Content $ListPath | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
    $dead = @($lines | Where-Object { $p = ConvertTo-GlobRegex $_; -not ($files | Where-Object { $p.IsMatch($_) } | Select-Object -First 1) })
    $dead | Should -BeNullOrEmpty
  }
}

# The native AOT GraphQL host (#3142) has its own list, read the same way: Test · Native AOT GraphQL runs only when a
# change reaches a path its build or run reads.
Describe '.github/native-aot-graphql-paths.txt' {
  BeforeAll {
    $script:GraphQLListPath = Join-Path $Root '.github' 'native-aot-graphql-paths.txt'
    $script:GraphQLPatterns = Get-PathListPattern -Path $GraphQLListPath
    function script:Test-GraphQLListed([string]$path) { return [bool](Select-PathListMatch -File @($path) -Pattern $script:GraphQLPatterns) }
  }

  It 'matches <path>' -ForEach @(
      @{ path = 'src/Whizbang.Transports.HotChocolate/Extensions/HotChocolateWhizbangExtensions.cs' },
      @{ path = 'src/Whizbang.Transports.HotChocolate/buildTransitive/Whizbang.Transports.HotChocolate.ILLink.xml' },
      @{ path = 'src/Whizbang.Transports.HotChocolate.Generators/GraphQLMutationTypeGenerator.cs' },
      @{ path = 'src/Whizbang.Core/Dispatcher.cs' }, @{ path = 'src/Whizbang.Generators/Whizbang.Generators.csproj' },
      @{ path = 'tests/Whizbang.NativeAot.GraphQL.Tests/Catalog.cs' },
      @{ path = 'tests/Whizbang.NativeAot.GraphQL.Tests/native-aot-warnings.txt' }, @{ path = 'tests/Directory.Build.props' },
      # every root file, as for the other host
      @{ path = 'Directory.Build.props' }, @{ path = 'Directory.Build.targets' }, @{ path = 'Directory.Packages.props' },
      @{ path = 'global.json' }, @{ path = 'nuget.config' }, @{ path = '.editorconfig' }, @{ path = '.config/dotnet-tools.json' },
      # the pipeline that runs it
      @{ path = '.github/workflows/ci.yml' }, @{ path = '.github/actions/setup-dotnet-retry/action.yml' },
      @{ path = '.github/native-aot-graphql-paths.txt' }, @{ path = '.github/scripts/Test-DiffTouchesPathList.ps1' },
      @{ path = '.github/scripts/Test-InertDiff.ps1' }, @{ path = '.github/scripts/Test-NativeAotWarningBaseline.ps1' }) {
    Test-GraphQLListed $path | Should -BeTrue
  }

  It 'does not match <path>, which the host never reads' -ForEach @(
      @{ path = 'tests/Whizbang.NativeAot.Integration.Tests/Dispatch/TaggedDispatchTests.cs' },
      @{ path = 'tests/Whizbang.Transports.HotChocolate.Tests/Unit/StartupStatusQueryTests.cs' },
      @{ path = 'samples/ECommerce/ECommerce.BFF.API/Program.cs' }, @{ path = 'scripts/Run-Tests.ps1' },
      @{ path = '.github/native-aot-paths.txt' }, @{ path = '.github/ci-images.txt' }) {
    Test-GraphQLListed $path | Should -BeFalse
  }

  It 'matches every file the test project compiles, references or imports from outside its own folder' {
    $projectDir = Join-Path $Root 'tests' 'Whizbang.NativeAot.GraphQL.Tests'
    $includes = @(Select-Xml -Path (Join-Path $projectDir 'Whizbang.NativeAot.GraphQL.Tests.csproj') -XPath '//Compile[@Include] | //ProjectReference[@Include] | //Import[@Project]' |
        ForEach-Object { if ($_.Node.HasAttribute('Project')) { $_.Node.GetAttribute('Project') } else { $_.Node.GetAttribute('Include') } } |
        Where-Object { $_.StartsWith('..') })
    $outside = @($includes | ForEach-Object { [System.IO.Path]::GetRelativePath($Root, [System.IO.Path]::GetFullPath((Join-Path $projectDir $_))) -replace '\\', '/' })
    $outside | Should -Contain 'src/Whizbang.Transports.HotChocolate/buildTransitive/SoftwareExtravaganza.Whizbang.Transports.HotChocolate.targets' -Because 'the host imports the package''s trimming roots; finding no import means this read is wrong'
    @($outside | Where-Object { -not (Test-GraphQLListed $_) }) | Should -BeNullOrEmpty -Because 'a change to a file the host compiles or imports must run it'
  }

  It 'has no pattern that matches no tracked file (a typo would silently skip the host)' {
    $files = @(git -C $Root ls-files)
    $files.Count | Should -BeGreaterThan 1000 -Because 'the job needs a full checkout for this test to mean anything'
    $lines = @(Get-Content $GraphQLListPath | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
    $dead = @($lines | Where-Object { $p = ConvertTo-GlobRegex $_; -not ($files | Where-Object { $p.IsMatch($_) } | Select-Object -First 1) })
    $dead | Should -BeNullOrEmpty
  }
}

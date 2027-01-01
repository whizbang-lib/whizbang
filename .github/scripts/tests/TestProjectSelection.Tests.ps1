# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Which test projects Run-Tests.ps1 -ProjectFilter and -ExcludeProjectFilter select (#2974). The script used to match a
# pattern against a project's full .csproj path when it built and counted, and against the bare DLL file name when it
# discovered what to run, so a pattern written for one form did the wrong thing at the other step: a path-shaped include
# built the solution for an hour and ran nothing, and a path-shaped exclude ran the project it excluded. An exclude given
# without -ProjectFilter or -Tag was not applied at all. scripts/lib/TestProjectSelection.psm1 holds the one rule every
# step uses: the pattern is a regular expression matched against the project name (its file name without .csproj or
# .dll), and a pattern that selects no project fails before anything builds.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  Import-Module (Join-Path $Root 'scripts' 'lib' 'TestProjectSelection.psm1') -Force

  $script:Projects = @(
    '/r/tests/Whizbang.Core.Tests/Whizbang.Core.Tests.csproj'
    '/r/tests/Whizbang.Data.EFCore.Postgres.Tests/Whizbang.Data.EFCore.Postgres.Tests.csproj'
    '/r/tests/Whizbang.Data.Dapper.Postgres.Tests/Whizbang.Data.Dapper.Postgres.Tests.csproj'
  )
}

Describe 'Get-TestProjectName' {
  It 'is <Expected> for <Path>' -ForEach @(
    @{ Path = '/r/tests/A.Tests/A.Tests.csproj'; Expected = 'A.Tests' }
    @{ Path = '/r/tests/A.Tests/bin/Release/net10.0/A.Tests.dll'; Expected = 'A.Tests' }
    @{ Path = 'tests\A.Tests\bin\Debug\net11.0\A.Tests.dll'; Expected = 'A.Tests' }
    @{ Path = 'Whizbang.Data.EFCore.Postgres.Tests.csproj'; Expected = 'Whizbang.Data.EFCore.Postgres.Tests' }
  ) {
    Get-TestProjectName -Path $Path | Should -Be $Expected
  }
}

Describe 'Test-TestProjectSelected' {
  It 'is <Expected> for the <Form> of <Name> with -ProjectFilter ''<Include>'' and -ExcludeProjectFilter ''<Exclude>''' -ForEach @(
    @{ Name = 'A.Tests'; Form = 'csproj'; Include = ''; Exclude = ''; Expected = $true }
    @{ Name = 'A.Tests'; Form = 'dll'; Include = ''; Exclude = ''; Expected = $true }
    @{ Name = 'A.Tests'; Form = 'csproj'; Include = '^A\.Tests$'; Exclude = ''; Expected = $true }
    @{ Name = 'A.Tests'; Form = 'dll'; Include = '^A\.Tests$'; Exclude = ''; Expected = $true }
    @{ Name = 'B.Tests'; Form = 'csproj'; Include = '^A\.Tests$'; Exclude = ''; Expected = $false }
    @{ Name = 'B.Tests'; Form = 'dll'; Include = '^A\.Tests$'; Exclude = ''; Expected = $false }
    @{ Name = 'A.Tests'; Form = 'csproj'; Include = ''; Exclude = '^A\.Tests$'; Expected = $false }
    @{ Name = 'A.Tests'; Form = 'dll'; Include = ''; Exclude = '^A\.Tests$'; Expected = $false }
    @{ Name = 'A.Tests'; Form = 'csproj'; Include = 'Tests'; Exclude = '^A\.'; Expected = $false }
    @{ Name = 'B.Tests'; Form = 'dll'; Include = 'Tests'; Exclude = '^A\.'; Expected = $true }
    # A path-shaped pattern selects nothing at either step: the path is not what is matched.
    @{ Name = 'A.Tests'; Form = 'csproj'; Include = 'A\.Tests[/\\]'; Exclude = ''; Expected = $false }
    @{ Name = 'A.Tests'; Form = 'dll'; Include = 'A\.Tests[/\\]'; Exclude = ''; Expected = $false }
    @{ Name = 'A.Tests'; Form = 'csproj'; Include = ''; Exclude = 'tests[/\\]A'; Expected = $true }
    @{ Name = 'A.Tests'; Form = 'dll'; Include = ''; Exclude = 'tests[/\\]A'; Expected = $true }
  ) {
    $path = if ($Form -eq 'csproj') { "/r/tests/$Name/$Name.csproj" } else { "/r/tests/$Name/bin/Release/net10.0/$Name.dll" }
    Test-TestProjectSelected -Path $path -ProjectFilter $Include -ExcludeProjectFilter $Exclude | Should -Be $Expected
  }
}

Describe 'Get-ProjectFilterError' {
  It 'is nothing for <Case>' -ForEach @(
    @{ Case = 'no filter'; Include = ''; Exclude = '' }
    @{ Case = 'an include that selects a project'; Include = 'EFCore\.Postgres'; Exclude = '' }
    @{ Case = 'an exclude that excludes a project'; Include = ''; Exclude = '^Whizbang\.Data\.EFCore\.Postgres\.Tests$' }
    @{ Case = 'the issue''s pattern for both forms, as an include'; Include = '(^|[/\\])Whizbang\.Data\.EFCore\.Postgres\.Tests(\.csproj)?$'; Exclude = '' }
    @{ Case = 'an include and an exclude that leave a project'; Include = 'Postgres'; Exclude = 'Dapper' }
  ) {
    Get-ProjectFilterError -ProjectPath $Projects -ProjectFilter $Include -ExcludeProjectFilter $Exclude | Should -BeNullOrEmpty
  }

  It 'refuses an include that selects no project, naming the pattern and what it is matched against' {
    $e = Get-ProjectFilterError -ProjectPath $Projects -ProjectFilter 'Nope'
    $e | Should -Match "-ProjectFilter 'Nope' selects no test project"
    $e | Should -Match 'project name'
    $e | Should -Not -Match 'path of'
  }

  It 'refuses a path-shaped include, saying it matches the path and not the name' {
    $e = Get-ProjectFilterError -ProjectPath $Projects -ProjectFilter 'Whizbang\.Data\.EFCore\.Postgres\.Tests[/\\]'
    $e | Should -Match ([regex]::Escape("-ProjectFilter 'Whizbang\.Data\.EFCore\.Postgres\.Tests[/\\]' selects no test project"))
    $e | Should -Match 'matches the path of 1 project'
    $e | Should -Match 'Whizbang\.Data\.EFCore\.Postgres\.Tests\b'
  }

  It 'refuses an exclude that excludes no project, so an "everything except X" run never runs X' {
    $e = Get-ProjectFilterError -ProjectPath $Projects -ExcludeProjectFilter 'Whizbang\.Data\.EFCore\.Postgres\.Tests[/\\]'
    $e | Should -Match ([regex]::Escape("-ExcludeProjectFilter 'Whizbang\.Data\.EFCore\.Postgres\.Tests[/\\]' excludes no test project"))
    $e | Should -Match 'matches the path of 1 project'
  }

  It 'refuses an include and an exclude that together leave no project' {
    $e = Get-ProjectFilterError -ProjectPath $Projects -ProjectFilter 'EFCore' -ExcludeProjectFilter 'Postgres'
    $e | Should -Match "-ProjectFilter 'EFCore' and -ExcludeProjectFilter 'Postgres' together leave no test project"
  }

  It 'refuses <Parameter> ''<Pattern>'', which is not a regular expression' -ForEach @(
    @{ Parameter = '-ProjectFilter'; Pattern = 'Core(' }
    @{ Parameter = '-ExcludeProjectFilter'; Pattern = '[Core' }
  ) {
    $splat = @{ ProjectPath = $Projects }
    $splat[$Parameter.TrimStart('-')] = $Pattern
    $e = Get-ProjectFilterError @splat
    $e | Should -Match ([regex]::Escape("$Parameter '$Pattern' is not a valid regular expression"))
  }

  It 'refuses an include when there is no test project at all' {
    Get-ProjectFilterError -ProjectPath @() -ProjectFilter 'Core' | Should -Match "selects no test project"
  }
}

Describe 'Get-DeclaredTestProjectPath' {
  BeforeAll {
    $script:Repo = Join-Path $TestDrive 'repo'
    foreach ($p in @(
        'tests/A.Tests/A.Tests.csproj'
        'tests/A.Tests/bin/Debug/net10.0/A.Tests.csproj'
        'tests/A.Tests/obj/A.Tests.csproj'
        'tests/Fixtures/Some.Fixtures.csproj'
        'samples/Shop/Shop.Tests/Shop.Tests.csproj'
        'samples/Shop/Shop.Api/Shop.Api.csproj'
        'src/Whizbang.Core/Whizbang.Core.csproj'
      )) {
      $full = Join-Path $Repo $p
      New-Item -ItemType Directory -Path (Split-Path $full) -Force | Out-Null
      Set-Content -LiteralPath $full -Value '<Project />'
    }
  }

  It 'lists every project under tests and samples, and none in build output or under src' {
    $names = @(Get-DeclaredTestProjectPath -RepoRoot $Repo | ForEach-Object { Get-TestProjectName $_ }) | Sort-Object
    $names | Should -Be @('A.Tests', 'Shop.Api', 'Shop.Tests', 'Some.Fixtures')
  }

  It 'lists nothing in a repository without tests or samples' {
    $empty = Join-Path $TestDrive 'empty'
    New-Item -ItemType Directory -Path $empty -Force | Out-Null
    @(Get-DeclaredTestProjectPath -RepoRoot $empty).Count | Should -Be 0
  }
}

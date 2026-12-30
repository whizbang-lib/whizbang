# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Which coverage reports the new-code coverage gate counts (#3235). A test module's TestResults keeps every run's
# reports, so a gate run over a working tree used to merge earlier runs' reports with the run being checked, and named
# uncovered lines that no longer hold the code they were measured on. Reports copied out of a tree (a CI artifact, the
# reports a build server gathers from several machines) belong to one run by construction, and their file times say
# when they were copied, so those are never refused.
#
# The gate itself runs here on small hand-written trees: which files it picks is the subject, not what the collector
# writes (Find-UncoveredNewLines.Tests.ps1 covers that on real reports).

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  Import-Module (Join-Path $Root 'scripts' 'lib' 'RunCoverageReports.psm1') -Force
  $script:Gate = Join-Path $Root 'scripts' 'Find-UncoveredNewLines.ps1'
  $script:RunStart = [datetime]::new(2026, 3, 4, 12, 0, 0, 500, [System.DateTimeKind]::Utc)
  $script:Before = $RunStart.AddHours(-3)
  $script:After = $RunStart.AddMinutes(5)

  function Get-UnixSecond([datetime]$Utc) { [System.DateTimeOffset]::new($Utc).ToUnixTimeSeconds() }

  # One Cobertura report of src/Lib/X.cs, whose line 1 ran and whose line 2 ran $Line2Hits times. $Collected is the
  # time the collector wrote in the report (none when omitted); $FileTime is the file's own.
  function New-Report([string]$Path, [int]$Line2Hits, [datetime]$FileTime, $Collected = $null) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    $stamp = if ($null -ne $Collected) { " timestamp=`"$(Get-UnixSecond $Collected)`"" } else { '' }
    Set-Content -LiteralPath $Path -Value ("<?xml version=`"1.0`" encoding=`"utf-8`" standalone=`"yes`"?>`n<coverage line-rate=`"1`" version=`"1.9`"$stamp>" +
      '<packages><package name="Lib"><classes><class name="X" filename="/_/src/Lib/X.cs"><lines>' +
      "<line number=`"1`" hits=`"1`" branch=`"False`" /><line number=`"2`" hits=`"$Line2Hits`" branch=`"False`" />" +
      '</lines></class></classes></package></packages></coverage>')
    (Get-Item -LiteralPath $Path).LastWriteTimeUtc = $FileTime
  }

  function New-Binary([string]$Path, [datetime]$FileTime) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Path) | Out-Null
    Set-Content -LiteralPath $Path -Value 'binary'
    (Get-Item -LiteralPath $Path).LastWriteTimeUtc = $FileTime
  }

  # A working tree with one built test module, A.Tests; returns the tree. Its reports go to Get-ResultsDir.
  function New-Tree {
    $tree = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path (Join-Path $tree 'src' 'Lib'), (Get-ResultsDir $tree) | Out-Null
    Set-Content -LiteralPath (Join-Path $tree 'src' 'Lib' 'X.cs') -Value "one();`ntwo();"
    Set-Content -LiteralPath (Join-Path (Split-Path -Parent (Get-ResultsDir $tree)) 'A.Tests.dll') -Value ''
    return $tree
  }
  function Get-ResultsDir([string]$Tree, [string]$Framework = 'net11.0') { Join-Path $Tree 'tests' 'A.Tests' 'bin' 'Release' $Framework 'TestResults' }
  function Get-Name($Files) { @($Files | ForEach-Object { Split-Path -Leaf $_ } | Sort-Object) }

  function Invoke-Gate([string]$CoverageRoot, [string]$SourceRoot, [string[]]$Extra = @()) {
    $summary = Join-Path $TestDrive "$([guid]::NewGuid().ToString('N')).json"
    $pwsh = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
    $out = & $pwsh -NoProfile -File $script:Gate -CoverageRoot $CoverageRoot -SourceRoot $SourceRoot -SummaryOutFile $summary @Extra 2>&1 | Out-String
    [pscustomobject]@{
      ExitCode = $LASTEXITCODE
      Output   = ($out -replace '\e\[[0-9;]*m', '' -replace '\s+\|?\s*', ' ')
      Summary  = if (Test-Path -LiteralPath $summary) { Get-Content -LiteralPath $summary -Raw | ConvertFrom-Json } else { $null }
    }
  }
}

Describe 'Select-CoverageReport' {
  It 'leaves out a report an earlier run left beside the module, and its binary report' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old.cobertura.xml') 1 $Before $Before
    New-Binary (Join-Path $dir 'old.coverage') $Before
    New-Report (Join-Path $dir 'new.cobertura.xml') 0 $After $After
    New-Binary (Join-Path $dir 'new.coverage') $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    $picked = Select-CoverageReport -CoverageRoot $tree

    Get-Name $picked.Cobertura | Should -Be @('new.cobertura.xml')
    Get-Name $picked.Binary | Should -Be @('new.coverage')
    $picked.LeftOut | Should -Be 2
    $picked.RunStartedUtc | Should -Be $RunStart
  }

  It 'reads when a report was collected from the report, not from its file time, which a copy changes' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old-copied-now.cobertura.xml') 1 $After $Before
    New-Report (Join-Path $dir 'new-with-old-file-time.cobertura.xml') 1 $Before $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    Get-Name (Select-CoverageReport -CoverageRoot $tree).Cobertura | Should -Be @('new-with-old-file-time.cobertura.xml')
  }

  It 'counts a report collected in the very second the run started' {
    $tree = New-Tree
    New-Report (Join-Path (Get-ResultsDir $tree) 'new.cobertura.xml') 1 $After $RunStart
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    (Select-CoverageReport -CoverageRoot $tree).LeftOut | Should -Be 0 -Because 'the collector writes whole seconds'
  }

  It 'goes by the file time of a report that does not say when it was collected' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old.cobertura.xml') 1 $Before
    New-Report (Join-Path $dir 'new.cobertura.xml') 1 $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    Get-Name (Select-CoverageReport -CoverageRoot $tree).Cobertura | Should -Be @('new.cobertura.xml')
  }

  It 'finds the run''s start from a directory inside the tree' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old.cobertura.xml') 1 $Before $Before
    New-Report (Join-Path $dir 'new.cobertura.xml') 1 $After $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    Get-Name (Select-CoverageReport -CoverageRoot (Join-Path $tree 'tests')).Cobertura | Should -Be @('new.cobertura.xml')
  }

  It 'takes an explicit start over the recorded one, so several runs can be counted together' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'first.cobertura.xml') 1 $Before $Before
    New-Report (Join-Path $dir 'second.cobertura.xml') 1 $After $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    Get-Name (Select-CoverageReport -CoverageRoot $tree -RunStartedUtc $Before.AddMinutes(-1)).Cobertura | Should -Be @('first.cobertura.xml', 'second.cobertura.xml')
  }

  It 'refuses reports in a tree when no run''s start is known' {
    $tree = New-Tree
    New-Report (Join-Path (Get-ResultsDir $tree) 'some.cobertura.xml') 1 $After $After

    { Select-CoverageReport -CoverageRoot $tree } | Should -Throw '*which run*-RunStartedUtc*'
  }

  It 'refuses a tree that holds only earlier runs'' reports' {
    $tree = New-Tree
    New-Report (Join-Path (Get-ResultsDir $tree) 'old.cobertura.xml') 1 $Before $Before
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    { Select-CoverageReport -CoverageRoot $tree } | Should -Throw '*every*older than the run*'
  }

  It 'refuses a tree whose binary reports outnumber the Cobertura reports of the run' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old.cobertura.xml') 1 $After $Before
    New-Binary (Join-Path $dir 'old.coverage') $After
    New-Report (Join-Path $dir 'new.cobertura.xml') 1 $After $After
    New-Binary (Join-Path $dir 'new.coverage') $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    { Select-CoverageReport -CoverageRoot $tree } | Should -Throw '*2 binary*1 Cobertura*' -Because 'a binary report says nothing of when it was collected, so a copied tree''s cannot be told apart'
  }

  It 'counts every report copied out of a tree, whatever its file time or the run recorded around it' {
    $tree = New-Tree
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart
    $gathered = Join-Path $tree '.covin'
    foreach ($leg in 'unit', 'pg-1') {
      $dir = Join-Path $gathered $leg 'tests' 'A.Tests' 'bin' 'Release' 'net11.0' 'TestResults'
      New-Report (Join-Path $dir "$leg.cobertura.xml") 1 $Before $Before
      New-Binary (Join-Path $dir "$leg.coverage") $Before
    }

    $picked = Select-CoverageReport -CoverageRoot $gathered

    $picked.Cobertura.Count | Should -Be 2
    $picked.Binary.Count | Should -Be 2
    $picked.LeftOut | Should -Be 0
  }

  # dotnet clean deletes a module's DLL and leaves its TestResults, and nothing deletes the bin of a project that is
  # gone, so a missing DLL does not make a report a gathered one (#3362).
  It 'judges a report left in <Under>/ by when it was collected though its module is gone, and its binary report' -ForEach @(
    @{ Under = 'tests' }, @{ Under = 'samples' }) {
    $tree = New-Tree
    New-Item -ItemType Directory -Path (Join-Path $tree '.git') | Out-Null
    $cleaned = Join-Path $tree $Under 'Gone.Tests' 'bin' 'Debug' 'net10.0' 'TestResults'
    New-Report (Join-Path $cleaned 'old.cobertura.xml') 1 $Before $Before
    New-Binary (Join-Path $cleaned 'old.coverage') $Before
    New-Report (Join-Path $cleaned 'cleaned-after-the-run.cobertura.xml') 1 $After $After
    New-Report (Join-Path (Get-ResultsDir $tree) 'new.cobertura.xml') 0 $After $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    $picked = Select-CoverageReport -CoverageRoot $tree

    Get-Name $picked.Cobertura | Should -Be @('cleaned-after-the-run.cobertura.xml', 'new.cobertura.xml')
    $picked.Binary.Count | Should -Be 0
    $picked.LeftOut | Should -Be 2
  }

  It 'judges them so in a git worktree, whose .git is a file, and from a directory inside it' {
    $tree = New-Tree
    Set-Content -LiteralPath (Join-Path $tree '.git') -Value 'gitdir: elsewhere'
    New-Report (Join-Path $tree 'tests' 'Gone.Tests' 'bin' 'Debug' 'net10.0' 'TestResults' 'old.cobertura.xml') 1 $Before $Before
    New-Report (Join-Path (Get-ResultsDir $tree) 'new.cobertura.xml') 0 $After $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    Get-Name (Select-CoverageReport -CoverageRoot (Join-Path $tree 'tests')).Cobertura | Should -Be @('new.cobertura.xml')
  }

  It 'counts every report gathered inside a repository, laid out as <Case>' -ForEach @(
    # reusable-quality.yml: every coverage-* artifact merged into one directory. An artifact holds its files from their
    # deepest common directory on, so tests/, the project or everything may be missing from the front.
    @{ Case = 'CI''s merged artifacts'; Dirs = @('coverage/tests/A.Tests/bin/Release/net11.0/TestResults', 'coverage/samples/S.Tests/bin/Release/net11.0/TestResults', 'coverage/B.Tests/bin/Release/net11.0/TestResults', 'coverage') }
    # Find-UncoveredNewLines.ps1 -DownloadFromRun: a directory per artifact.
    @{ Case = 'the artifacts of -DownloadFromRun'; Dirs = @('coverage-ci/coverage-unit/tests/A.Tests/bin/Release/net11.0/TestResults', 'coverage-ci/coverage-azureblob') }
    # The build servers' merge: one archive of tests/ and samples/ per leg.
    @{ Case = 'the build servers'' legs'; Dirs = @('.covin/unit/tests/A.Tests/bin/Release/net11.0/TestResults', '.covin/pg-1/samples/S.Tests/bin/Release/net11.0/TestResults') }) {
    $tree = New-Tree
    New-Item -ItemType Directory -Path (Join-Path $tree '.git') | Out-Null
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart
    foreach ($dir in $Dirs) {
      New-Report (Join-Path $tree $dir 'a.cobertura.xml') 1 $Before $Before
      New-Binary (Join-Path $tree $dir 'a.coverage') $Before
    }

    $picked = Select-CoverageReport -CoverageRoot (Join-Path $tree ($Dirs[0] -split '/')[0])

    $picked.Cobertura.Count | Should -Be $Dirs.Count
    $picked.Binary.Count | Should -Be $Dirs.Count
    $picked.LeftOut | Should -Be 0
  }

  It 'returns nothing for a directory with no report' {
    $empty = Join-Path $TestDrive 'empty'
    New-Item -ItemType Directory -Force -Path $empty | Out-Null

    (Select-CoverageReport -CoverageRoot $empty).Cobertura.Count | Should -Be 0
  }
}

Describe 'Get-RunCoberturaReport (#3333)' {
  It 'answers the run''s report whatever framework it was built for, and how many it left out' {
    $tree = New-Tree
    New-Report (Join-Path (Get-ResultsDir $tree 'net10.0') 'high.cobertura.xml') 1 $Before $Before
    Set-Content -LiteralPath (Join-Path (Split-Path -Parent (Get-ResultsDir $tree 'net10.0')) 'A.Tests.dll') -Value ''
    New-Report (Join-Path (Get-ResultsDir $tree) 'low.cobertura.xml') 0 $After $After

    $picked = Get-RunCoberturaReport -TestsRoot (Join-Path $tree 'tests') -RunStartedUtc $RunStart

    Get-Name $picked.Cobertura | Should -Be @('low.cobertura.xml')
    $picked.LeftOut | Should -Be 1
  }

  It 'leaves out an earlier report whose module a clean has since deleted' {
    $tree = New-Tree
    New-Report (Join-Path (Get-ResultsDir $tree 'net10.0') 'high.cobertura.xml') 1 $Before $Before
    New-Report (Join-Path (Get-ResultsDir $tree) 'low.cobertura.xml') 0 $After $After

    $picked = Get-RunCoberturaReport -TestsRoot (Join-Path $tree 'tests') -RunStartedUtc $RunStart

    Get-Name $picked.Cobertura | Should -Be @('low.cobertura.xml') -Because 'dotnet clean deletes the DLL and leaves TestResults'
    $picked.LeftOut | Should -Be 1
  }

  It 'fails when the run left no report, with <Case>' -ForEach @(
    @{ Case = 'none at all'; Files = @() }
    @{ Case = 'an earlier run''s report'; Files = @('old.cobertura.xml') }
    @{ Case = 'only a binary report of the run'; Files = @('new.coverage') }) {
    $tree = New-Tree
    foreach ($file in $Files) {
      $path = Join-Path (Get-ResultsDir $tree) $file
      if ($file -like '*.coverage') { New-Binary $path $After } else { New-Report $path 1 $Before $Before }
    }

    { Get-RunCoberturaReport -TestsRoot (Join-Path $tree 'tests') -RunStartedUtc $RunStart } | Should -Throw '*left no Cobertura report*'
  }
}

Describe 'Find-UncoveredNewLines.ps1 counts only the run being checked (#3235)' {
  It 'reports the run''s own gap, not one an earlier report hides, and says what it left out' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old.cobertura.xml') 1 $Before $Before
    New-Report (Join-Path $dir 'new.cobertura.xml') 0 $After $After
    Write-CoverageRunStart -RepoRoot $tree -StartedUtc $RunStart

    $r = Invoke-Gate $tree $tree

    $r.ExitCode | Should -Be 0
    $r.Summary.UncoveredLines | Should -Be 1 -Because 'the run never ran line 2; only an earlier run did'
    $r.Output | Should -Match 'Left out 1 coverage report'
  }

  It 'fails without a number when it cannot tell which run a tree''s reports belong to' {
    $tree = New-Tree
    New-Report (Join-Path (Get-ResultsDir $tree) 'some.cobertura.xml') 1 $After $After

    $r = Invoke-Gate $tree $tree

    $r.ExitCode | Should -Not -Be 0
    $r.Summary | Should -BeNullOrEmpty
    $r.Output | Should -Match 'which run'
  }

  It 'takes -RunStartedUtc for a tree tested without Run-Tests.ps1' {
    $tree = New-Tree
    $dir = Get-ResultsDir $tree
    New-Report (Join-Path $dir 'old.cobertura.xml') 1 $Before $Before
    New-Report (Join-Path $dir 'new.cobertura.xml') 0 $After $After

    $r = Invoke-Gate $tree $tree @('-RunStartedUtc', $RunStart.ToString('o'))

    $r.ExitCode | Should -Be 0
    $r.Summary.UncoveredLines | Should -Be 1
  }

  It 'counts gathered reports with old file times, as the merge of several machines'' reports does' {
    $tree = New-Tree
    $gathered = Join-Path $tree 'coverage'
    New-Report (Join-Path $gathered 'unit' 'tests' 'A.Tests' 'bin' 'Release' 'net11.0' 'TestResults' 'a.cobertura.xml') 0 $Before $Before
    New-Report (Join-Path $gathered 'pg-1' 'tests' 'A.Tests' 'bin' 'Release' 'net11.0' 'TestResults' 'b.cobertura.xml') 1 $After $After

    $r = Invoke-Gate $gathered $tree

    $r.ExitCode | Should -Be 0
    $r.Summary.UncoveredLines | Should -Be 0
    $r.Output | Should -Not -Match 'Left out'
  }
}

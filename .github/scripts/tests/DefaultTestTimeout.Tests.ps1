# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A test that waits forever used to hold its whole module (#2733): it never finished, the keyed [NotInParallel] tests
# queued behind it never started, and only the hang dump ended the module, with nothing in the TRX to name the test.
# Every test module now runs its tests under a default timeout (tests/DefaultTestTimeout.cs, compiled into every test
# project by Directory.Build.props), so such a hang is one named failing test and the rest of the module runs on.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:SharedFile = Join-Path $Root 'tests' 'DefaultTestTimeout.cs'
}

# The projects are found and read the way the build reads them: every tracked project file, evaluated by MSBuild (no
# build, no restore), so a test project is one whose evaluated WhizbangTestType names a test runner, and what it
# compiles is what MSBuild resolves, wherever the line that adds it lives. The dot folders (.github's coverage shapes,
# .claude) hold no product test projects.
Describe 'Every test project runs under the default test timeout (#2733)' {
  BeforeAll {
    $projects = @(& git -C $Root ls-files -- '*.csproj' | Where-Object { $_ -notmatch '(^|/)\.' })
    # scripts/lib/ProjectEvaluation.psm1 reads the JSON alone (standard error and any text before it are not part of it)
    # and turns a project MSBuild cannot evaluate into a message naming it.
    $module = Join-Path $Root 'scripts' 'lib' 'ProjectEvaluation.psm1'
    $script:Evaluated = @($projects | ForEach-Object -ThrottleLimit 8 -Parallel {
        Import-Module $using:module
        $project = $_
        $output = & dotnet msbuild (Join-Path $using:Root $project) -nologo -getProperty:WhizbangTestType -getItem:Compile 2>&1
        try {
          ConvertFrom-ProjectEvaluation -Project $project -ExitCode $LASTEXITCODE -Output $output | Add-Member -NotePropertyName Error -NotePropertyValue $null -PassThru
        }
        catch {
          [pscustomobject]@{ Project = $project; Type = ''; Compiled = @(); Error = $_.Exception.Message }
        }
      })
    $script:TestProjects = @($Evaluated | Where-Object { $_.Type -and $_.Type -ne 'Benchmark' })
  }

  It 'evaluates every project' {
    $failed = @($Evaluated | Where-Object Error)
    $failed.Error | Should -BeNullOrEmpty -Because 'a project MSBuild cannot evaluate is a project this check cannot see'
  }

  It 'finds the test projects under tests/ and samples/' {
    @($TestProjects | Where-Object Project -Like 'tests/*').Count | Should -BeGreaterThan 50 -Because 'with no test project found the check below would pass on nothing'
    @($TestProjects | Where-Object Project -Like 'samples/*').Count | Should -BeGreaterThan 5
  }

  It 'compiles tests/DefaultTestTimeout.cs into every test project' {
    $expected = [System.IO.Path]::GetFullPath($SharedFile)
    $missing = @($TestProjects | Where-Object { $_.Compiled -notcontains $expected })
    $missing.Project | Should -BeNullOrEmpty -Because 'a test project without it runs a test that never completes until the hang dump ends the module'
  }

  # #3306: the hook floor is compiled in the same way, so no hook of any test project gives up before a container start
  # it waits on reports its own failure.
  It 'compiles tests/DefaultHookTimeout.cs into every test project' {
    $expected = [System.IO.Path]::GetFullPath((Join-Path $Root 'tests' 'DefaultHookTimeout.cs'))
    $missing = @($TestProjects | Where-Object { $_.Compiled -notcontains $expected })
    $missing.Project | Should -BeNullOrEmpty -Because 'a test project without it bounds its hooks by TUnit''s five-minute default, shorter than a container start'
  }
}

# The default must end a hung test before the hang dump ends its module, or the module dies with the test unnamed in
# its TRX, as before. The hang dump counts time with no test activity, which starts no earlier than the hung test did,
# so a default shorter than every suite's hang dump timeout always fires first. The suites are derived from the files.
Describe 'The default test timeout fires before any suite''s hang dump (#2733)' {
  BeforeAll {
    $declared = @(Select-String -LiteralPath $SharedFile -Pattern '^\s*internal const int DEFAULT_MINUTES = (\d+);\s*$')
    $script:DefaultMinutes = if ($declared.Count -eq 1) { [int]$declared[0].Matches[0].Groups[1].Value } else { 0 }
    $script:HangDumps = @(Get-ChildItem -Path (Join-Path $Root '.github' 'workflows') -Filter 'reusable-test-*.yml' |
        ForEach-Object { Select-String -LiteralPath $_.FullName -Pattern 'Run-Tests\.ps1.*-HangDumpTimeout (\d+)([smh])\b' } |
        ForEach-Object { [pscustomobject]@{
            Where   = "$($_.Filename):$($_.LineNumber)"
            Minutes = [double]$_.Matches[0].Groups[1].Value * @{ s = 1 / 60; m = 1; h = 60 }[$_.Matches[0].Groups[2].Value]
          } })
  }

  It 'reads the default from tests/DefaultTestTimeout.cs' {
    $DefaultMinutes | Should -BeGreaterThan 0 -Because 'the file declares DEFAULT_MINUTES exactly once'
  }

  It 'finds the suites'' hang dump timeouts' {
    $HangDumps.Count | Should -BeGreaterThan 0 -Because 'with none found the check below would pass on nothing'
  }

  It 'is shorter than every hang dump timeout' {
    $tooLong = @($HangDumps | Where-Object { $_.Minutes -le $DefaultMinutes })
    $tooLong.Where | Should -BeNullOrEmpty -Because "the default is $DefaultMinutes minutes"
  }
}

# shapes/TimeoutRunner compiles tests/DefaultTestTimeout.cs as every test project does and runs a test that never
# completes, with a test queued behind it on the same [NotInParallel] key, under `dotnet test` as Run-Tests.ps1 runs
# every suite. WHIZBANG_DEFAULT_TEST_TIMEOUT shortens the default to 2 s, which also proves the override reaches the
# run. The hang dump is only the backstop that ends the module if the default never fires.
Describe 'A test that never completes fails on the default timeout and its module runs on (#2733)' {
  BeforeAll {
    $shapes = Join-Path $PSScriptRoot 'shapes'
    $script:Out = Join-Path ([System.IO.Path]::GetTempPath()) "whizbang-timeout-$([guid]::NewGuid().ToString('N'))"
    $build = & dotnet build (Join-Path $shapes 'TimeoutRunner' 'TimeoutRunner.csproj') -c Release "-p:ShapesOut=$Out/" -nologo -v q 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Building shapes/TimeoutRunner failed:`n$($build -join "`n")" }
    $module = Join-Path 'bin' 'TimeoutRunner' 'Release' 'net11.0' 'TimeoutRunner.dll'
    $script:Results = Join-Path $Out 'TestResults'

    # From the shapes directory, so the repository's global.json puts `dotnet test` on the testing platform.
    $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    foreach ($a in 'test', '--root-directory', $Out, '--test-modules', $module, '--results-directory', $Results, '--report-trx', '--hangdump', '--hangdump-timeout', '60s', '--hangdump-type', 'Mini') { $psi.ArgumentList.Add($a) }
    $psi.WorkingDirectory = $shapes
    $psi.Environment['WHIZBANG_DEFAULT_TEST_TIMEOUT'] = '2s'
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $script:Ended = $process.WaitForExit(180000)
    if (-not $Ended) { $process.Kill($true); $process.WaitForExit() }
    $script:ExitCode = $process.ExitCode
    $script:Output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()

    # The outcome and message of each test, from the module's TRX.
    $script:Outcomes = @{}
    foreach ($trx in @(Get-ChildItem -Path $Results -Filter '*.trx' -Recurse -ErrorAction SilentlyContinue)) {
      $xml = [xml](Get-Content -LiteralPath $trx.FullName -Raw)
      foreach ($result in $xml.TestRun.Results.UnitTestResult) {
        $Outcomes[$result.testName] = [pscustomobject]@{ Outcome = $result.outcome; Message = [string]$result.Output.ErrorInfo.Message }
      }
    }
  }

  AfterAll {
    if ($Out -and (Test-Path -LiteralPath $Out)) { Remove-Item -LiteralPath $Out -Recurse -Force }
  }

  It 'ends the module on its own and fails the run' {
    $Ended | Should -BeTrue -Because "the module was still running after 180 s:`n$Output"
    $ExitCode | Should -Not -Be 0
    $Output | Should -Not -Match 'Hang dump timeout' -Because 'the default, not the hang dump, must end the hung test'
  }

  It 'fails the test that never completes, by name, on the timeout' {
    $Outcomes['NeverCompletesAsync'].Outcome | Should -Be 'Failed' -Because "the run wrote:`n$Output"
    $Outcomes['NeverCompletesAsync'].Message | Should -Match "Test 'NeverCompletesAsync' timed out after 00:00:02"
  }

  It 'runs the test queued behind it on the same key' {
    $Outcomes['QueuedBehindTheHangAsync'].Outcome | Should -Be 'Passed' -Because "the run wrote:`n$Output"
  }
}

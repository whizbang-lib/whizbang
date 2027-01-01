# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A test module that hangs used to hold its suite until the job's own limit canceled it (#2402): no result, no
# dump, nothing naming the test, and the canceled suite then aborted the coverage and Sonar jobs after it. Every
# suite now runs its modules with the testing platform's hang dump (Run-Tests.ps1 -HangDumpTimeout): after that
# long with no test activity a module prints the tests still running, writes <process>_<pid>_hang.dmp and the
# test list <process>_<pid>_hang.log to its TestResults (the process is `dotnet` under `dotnet test`), and is
# killed, so the suite fails with the dump still to upload.
#
# The timeout is a time with no test activity, not the module's whole run (a module that finished 3591 tests in
# 88 s was dumped by a 45 s timeout only when one test then ran 55 s with nothing else moving). So it is checked
# against the job, not the suites' durations: at least 5 minutes, far above any wait a passing test makes, and at
# most half the job's limit, so a hang in a module that starts late still dumps, and uploads, before the job is
# canceled. The suites are derived from the files, so a new reusable-test-*.yml is checked as well.
#
# A suite whose modules start containers has a lower bound of its own (#3311). A container or emulator start has a
# deadline (ReaperFreeContainers.DefaultStartDeadline, held equal to DefaultHookTimeout.START_DEADLINE_MINUTES in
# tests/DefaultHookTimeout.cs, #3306) and fails naming the step it waited on when that passes. A start makes no test
# activity, so a hang dump that fires first kills the module with only "Hang dump timeout" and the start's own
# diagnosis is lost. Those suites' timeout is therefore at least the start deadline plus a margin, read from that
# file rather than repeated here; the upper bound still holds, so the job limit is raised with it. The two bounds
# keep both reports: the start's failure before the hang dump, and the hang dump before the job is canceled.

BeforeDiscovery {
  $root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Suites = @(Get-ChildItem -Path (Join-Path $root '.github' 'workflows') -Filter 'reusable-test-*.yml' |
      Where-Object { (Get-Content -LiteralPath $_.FullName -Raw) -match 'Run-Tests\.ps1' } |
      ForEach-Object { @{ Workflow = $_.Name; Path = $_.FullName } })

  # The test projects, as Run-Tests.ps1 selects them: by <WhizbangTestType> for -Mode and <WhizbangTestTags> for -Tag.
  # A project starts containers when it is tagged Docker or when any of its sources imports the container fixtures or
  # Testcontainers. Only Integration-type projects count: Unit and Component projects run with no infrastructure, and
  # Whizbang.Testing.Tests imports the fixtures' namespace only to test their rules.
  $projects = @(Get-ChildItem -Path (Join-Path $root 'tests'), (Join-Path $root 'samples') -Recurse -Filter '*.csproj' |
      Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
      ForEach-Object {
        $content = Get-Content -LiteralPath $_.FullName -Raw
        if ($content -notmatch '<WhizbangTestType>([^<]+)</WhizbangTestType>') { return }
        $type = $Matches[1].Trim()
        $tags = if ($content -match '<WhizbangTestTags>([^<]+)</WhizbangTestTags>') { @($Matches[1] -split ';' | ForEach-Object Trim) } else { @() }
        $imports = @(Get-ChildItem -Path $_.DirectoryName -Recurse -Filter '*.cs' |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |
            Select-String -Pattern '^using (Whizbang\.Testing\.Containers|DotNet\.Testcontainers)\b' -List).Count -gt 0
        [pscustomobject]@{ Name = $_.BaseName; Type = $type; Tags = $tags; StartsContainers = $type -eq 'Integration' -and ($tags -contains 'Docker' -or $imports) }
      })
  $modeTypes = @{ Unit = 'Unit'; AiUnit = 'Unit'; Component = 'Component'; AiComponent = 'Component'; Integration = 'Integration'; AiIntegrations = 'Integration' }
  foreach ($suite in $Suites) {
    $text = Get-Content -LiteralPath $suite.Path -Raw
    $mode = [regex]::Match($text, 'Run-Tests\.ps1 -Mode (\w+)').Groups[1].Value
    $tag = [regex]::Match($text, 'Run-Tests\.ps1 [^\n]*?-Tag (\w+)').Groups[1].Value
    $selected = @($projects | Where-Object { $_.Type -eq $modeTypes[$mode] -and (-not $tag -or $_.Tags -contains $tag) })
    $suite.Projects = $selected.Name
    $suite.StartsContainers = @($selected | Where-Object StartsContainers).Count -gt 0
    # The independent fact: the suite configures Testcontainers for its run.
    $suite.ConfiguresTestcontainers = $text -match 'TESTCONTAINERS_'
  }
  $script:ContainerSuites = @($Suites | Where-Object StartsContainers)
}

BeforeAll {
  # The steps of a workflow in order: each one's if, uses and full text, split at the "      - " step markers.
  function Get-WorkflowStep([string]$Path) {
    $steps = [System.Collections.Generic.List[object]]::new()
    $current = $null
    foreach ($line in Get-Content -LiteralPath $Path) {
      if ($line -match '^      - (.*)$') {
        if ($current) { $steps.Add($current) }
        $current = [pscustomobject]@{ Index = $steps.Count; If = ''; Uses = ''; Text = [System.Collections.Generic.List[string]]::new() }
        $line = "        $($Matches[1])"
      }
      elseif ($line -match '^\s{0,5}\S') {
        if ($current) { $steps.Add($current); $current = $null }
        continue
      }
      if (-not $current) { continue }
      $current.Text.Add($line)
      if ($line -match '^        if:\s*(.+?)\s*$') { $current.If = $Matches[1] }
      if ($line -match '^        uses:\s*(\S+)') { $current.Uses = $Matches[1] }
    }
    if ($current) { $steps.Add($current) }
    , $steps
  }

  # A platform timeout as Run-Tests.ps1 accepts it (a whole number of s, m or h), in minutes.
  function ConvertTo-Minutes([string]$Timeout) {
    if ($Timeout -notmatch '^([1-9][0-9]*)([smh])$') { throw "Not a Run-Tests.ps1 hang dump timeout: '$Timeout'." }
    [double]$Matches[1] * @{ s = 1 / 60; m = 1; h = 60 }[$Matches[2]]
  }
}

Describe 'Every test suite takes a hang dump (#2402)' {
  It 'finds the suites' {
    $Suites.Count | Should -BeGreaterThan 0 -Because 'with no suite found every check below would pass on nothing'
  }

  Context '<Workflow>' -ForEach $Suites {
    BeforeAll {
      $script:Steps = Get-WorkflowStep $Path
      $script:Runs = @($Steps | Where-Object { $_.Text -match '^\s+run:.*Run-Tests\.ps1' })
      $script:JobLimit = [int](@(Get-Content -LiteralPath $Path | Where-Object { $_ -match '^    timeout-minutes:\s*(\d+)\s*$' } |
            ForEach-Object { [int]($_ -replace '\D', '') })[0])
    }

    It 'runs every module with a hang dump timeout of at least 5 minutes and at most half the job limit' {
      $Runs.Count | Should -BeGreaterThan 0
      $JobLimit | Should -BeGreaterThan 0 -Because 'the job states its limit'
      foreach ($run in $Runs) {
        $line = ($run.Text | Where-Object { $_ -match '^\s+run:.*Run-Tests\.ps1' }) -join "`n"
        $line | Should -Match '-HangDumpTimeout (\S+)' -Because "every Run-Tests.ps1 call must pass it: $line"
        $minutes = ConvertTo-Minutes ([regex]::Match($line, '-HangDumpTimeout (\S+)').Groups[1].Value)
        $minutes | Should -BeGreaterOrEqual 5
        $minutes | Should -BeLessOrEqual ($JobLimit / 2)
      }
    }

    It 'uploads the hang dumps and their test lists after the last test run, when the job fails or is canceled' {
      $upload = @($Steps | Where-Object { $_.Uses -like 'actions/upload-artifact@*' -and ($_.Text -join "`n") -match '_hang\.dmp' })
      $upload.Count | Should -Be 1
      $upload[0].If | Should -Match 'failure\(\)'
      $upload[0].If | Should -Match 'cancelled\(\)' # review-checks:allow (GitHub expression function name)
      $text = $upload[0].Text -join "`n"
      # TestResults/*_stalled.log: the tests a stalled module was still running, which it writes itself (#2733).
      foreach ($glob in 'TestResults/*_hang.dmp', 'TestResults/*_hang.log', 'tests/**/TestResults/*_hang.dmp', 'tests/**/TestResults/*_hang.log', 'samples/**/TestResults/*_hang.dmp', 'samples/**/TestResults/*_hang.log', 'TestResults/*_stalled.log') {
        $text | Should -Match ([regex]::Escape($glob))
      }
      $upload[0].Index | Should -BeGreaterThan ($Runs | Measure-Object -Property Index -Maximum).Maximum
    }
  }
}

Describe 'A suite that starts containers dumps a hang only after a container start has failed on its own (#3311)' {
  BeforeAll {
    $root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
    $hook = Get-Content -LiteralPath (Join-Path $root 'tests' 'DefaultHookTimeout.cs') -Raw
    $script:StartDeadline = [int][regex]::Match($hook, 'const int START_DEADLINE_MINUTES = (\d+);').Groups[1].Value
    # Time for the start to report its failure and the module to move on before a dump can fire.
    $script:Margin = 5
  }

  It 'reads the start deadline from tests/DefaultHookTimeout.cs' {
    $StartDeadline | Should -BeGreaterThan 0 -Because 'START_DEADLINE_MINUTES must be found, or every bound below is 5 minutes'
  }

  It 'finds the suites that start containers' {
    $ContainerSuites.Count | Should -BeGreaterThan 0 -Because 'with none found the check below passes on nothing'
  }

  # The suites are found from the projects they run; cross-checked against what their workflows configure, so a
  # derivation that finds too few fails here.
  It 'finds <Workflow> as one that starts containers when it configures Testcontainers' -ForEach $Suites {
    $Projects.Count | Should -BeGreaterThan 0 -Because "its -Mode and -Tag must select test projects"
    if ($ConfiguresTestcontainers) { $StartsContainers | Should -BeTrue -Because "it runs $($Projects -join ', ')" }
  }

  It 'gives <Workflow> a hang dump timeout at least the start deadline plus the margin' -ForEach $ContainerSuites {
    foreach ($line in @(Get-Content -LiteralPath $Path | Where-Object { $_ -match '^\s+run:.*Run-Tests\.ps1' })) {
      $minutes = ConvertTo-Minutes ([regex]::Match($line, '-HangDumpTimeout (\S+)').Groups[1].Value)
      $minutes | Should -BeGreaterOrEqual ($StartDeadline + $Margin) -Because "a container start may take $StartDeadline minutes before it fails naming its step: $line"
    }
  }
}

# The checks above prove every suite asks for a hang dump; this one proves the platform honors the request the way
# the suites make it. It is not a given: with the extension and platform at 2.0.2, a module run under `dotnet test`
# (server mode, as Run-Tests.ps1 runs every suite) accepted --hangdump and never dumped, while the same module run
# directly did. So shapes/HangRunner, built from the repository's package versions, runs a test that never completes
# under `dotnet test` with the options Run-Tests.ps1 passes. The cap only bounds the failure: a dump that fires ends
# the module in seconds.
Describe 'The hang dump fires under dotnet test (#2402)' {
  BeforeAll {
    $shapes = Join-Path $PSScriptRoot 'shapes'
    $script:Out = Join-Path ([System.IO.Path]::GetTempPath()) "whizbang-hang-$([guid]::NewGuid().ToString('N'))"
    $build = & dotnet build (Join-Path $shapes 'HangRunner' 'HangRunner.csproj') -c Release "-p:ShapesOut=$Out/" -nologo -v q 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Building shapes/HangRunner failed:`n$($build -join "`n")" }
    $module = Join-Path 'bin' 'HangRunner' 'Release' 'net11.0' 'HangRunner.dll'
    # Since Testing Platform 2.5 `dotnet test` writes the dump and its test list to TestResults under its own working
    # directory, not the module's; Run-Tests.ps1 runs from the repository root, so the suites upload TestResults there.
    $script:Results = Join-Path $shapes 'TestResults'
    if (Test-Path -LiteralPath $Results) { Remove-Item -LiteralPath $Results -Recurse -Force }

    # From the shapes directory, so the repository's global.json puts `dotnet test` on the testing platform.
    $psi = [System.Diagnostics.ProcessStartInfo]::new('dotnet')
    foreach ($a in 'test', '--root-directory', $Out, '--test-modules', $module, '--hangdump', '--hangdump-timeout', '5s') { $psi.ArgumentList.Add($a) }
    $psi.WorkingDirectory = $shapes
    # The module's own stall report (tests/StalledTestReport.cs, compiled into HangRunner as into every test module):
    # on before the hang dump fires, so it is written while the hung test still runs (#2733).
    $psi.Environment['WHIZBANG_STALLED_TEST_REPORT_AFTER'] = '2s'
    $psi.Environment['WHIZBANG_STALLED_TEST_REPORT_DIRECTORY'] = $Results
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $script:Ended = $process.WaitForExit(180000)
    if (-not $Ended) { $process.Kill($true); $process.WaitForExit() }
    $script:ExitCode = $process.ExitCode
    $script:Output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
  }

  AfterAll {
    if ($Out -and (Test-Path -LiteralPath $Out)) { Remove-Item -LiteralPath $Out -Recurse -Force }
    if ($Results -and (Test-Path -LiteralPath $Results)) { Remove-Item -LiteralPath $Results -Recurse -Force }
  }

  It 'ends the hung module and fails the run' {
    $Ended | Should -BeTrue -Because "the hang dump must end the module; it was still running after 180 s:`n$Output"
    $ExitCode | Should -Not -Be 0
  }

  It 'names the test that was still running' {
    $Output | Should -Match 'Hang dump timeout'
    $Output | Should -Match 'NeverCompletesAsync'
  }

  It 'writes the dump and its test list to TestResults in the working directory, where the suites upload them from' {
    @(Get-ChildItem -Path $Results -Filter '*_hang.dmp' -ErrorAction SilentlyContinue).Count | Should -Be 1
    @(Get-ChildItem -Path $Results -Filter '*_hang.log' -ErrorAction SilentlyContinue).Count | Should -Be 1
  }

  # The platform prints its list only after it names the dump file, and naming it can throw (#2733: a
  # BadImageFormatException reading the entry assembly's attributes, about one run in six with the CI suites' options),
  # which aborts the module with no list at all. The module's own report does not depend on the platform.
  It 'names the test still running in the module''s own stall report, whatever becomes of the dump' {
    $reports = @(Get-ChildItem -Path $Results -Filter 'HangRunner_*_stalled.log' -ErrorAction SilentlyContinue)
    $reports.Count | Should -Be 1 -Because "the run wrote:`n$((Get-ChildItem -Path $Results -File -ErrorAction SilentlyContinue | ForEach-Object Name) -join "`n")`n$Output"
    $text = Get-Content -LiteralPath $reports[0].FullName -Raw
    $text | Should -Match 'No test in this module has started or finished for 00:00:02'
    $text | Should -Match 'HangRunner\.Hang\.NeverCompletesAsync'
  }
}

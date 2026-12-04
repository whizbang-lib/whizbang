# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A test module that stops making progress is ended by the testing platform's hang dump, which prints the tests still
# running only after it has named the dump file. When naming the file throws (#2733: a BadImageFormatException reading
# the entry assembly's attributes, with coverage, the TRX report and the crash dump all on), the process aborts with no
# list, no dump and no TRX, and the hung test cannot be named. So every test module also reports its own stalls
# (tests/StalledTestReport.cs): after a quiet period with no test starting or finishing it writes the tests still
# running to <module>_<pid>_stalled.log. scripts/lib/StalledTestReport.psm1 is the runner's half: the settings that
# turn the report on, and printing what the modules wrote once the run ends.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  Import-Module (Join-Path $Root 'scripts' 'lib' 'StalledTestReport.psm1') -Force
}

Describe 'Get-StalledTestReportEnvironment' {
  It 'reports a stall after half of the hang dump timeout <Timeout>, so the report is written before the dump ends the module' -ForEach @(
    @{ Timeout = '10m'; After = '300s' }
    @{ Timeout = '90s'; After = '45s' }
    @{ Timeout = '1h'; After = '1800s' }
    @{ Timeout = '7s'; After = '3s' }
    @{ Timeout = '1s'; After = '1s' }) {
    $settings = Get-StalledTestReportEnvironment -HangDumpTimeout $Timeout -ResultsDirectory '/r/TestResults'
    $settings['WHIZBANG_STALLED_TEST_REPORT_AFTER'] | Should -Be $After
    $settings['WHIZBANG_STALLED_TEST_REPORT_DIRECTORY'] | Should -Be '/r/TestResults'
  }

  It 'refuses the timeout <Timeout>, which it cannot halve' -ForEach @(@{ Timeout = '10' }, @{ Timeout = '0m' }, @{ Timeout = '10min' }) {
    { Get-StalledTestReportEnvironment -HangDumpTimeout $Timeout -ResultsDirectory '/r/TestResults' } | Should -Throw "*$Timeout*"
  }

  It 'turns the report off when no hang dump was asked for' {
    $settings = Get-StalledTestReportEnvironment -HangDumpTimeout '' -ResultsDirectory '/r/TestResults'
    $settings.Keys | Should -Contain 'WHIZBANG_STALLED_TEST_REPORT_AFTER' -Because 'a value left over from an earlier run must be cleared, not inherited'
    $settings['WHIZBANG_STALLED_TEST_REPORT_AFTER'] | Should -BeNullOrEmpty
    $settings['WHIZBANG_STALLED_TEST_REPORT_DIRECTORY'] | Should -BeNullOrEmpty
  }
}

Describe 'Write-StalledTestReport' {
  BeforeEach {
    $script:Results = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $Results | Out-Null
  }

  It 'prints every report a module wrote and returns their paths' {
    Set-Content -LiteralPath (Join-Path $Results 'A.Tests_11_stalled.log') -Value "No test in this module has started or finished for 00:05:00.`n  [00:07:00] Ns.A.HangsAsync"
    Set-Content -LiteralPath (Join-Path $Results 'B.Tests_22_stalled.log') -Value '  [00:05:00] Ns.B.HangsAsync'
    $printed = & { Write-StalledTestReport -ResultsDirectory $Results } 6>&1 | Out-String
    $printed | Should -Match 'A\.Tests_11_stalled\.log'
    $printed | Should -Match 'Ns\.A\.HangsAsync'
    $printed | Should -Match 'B\.Tests_22_stalled\.log'
    $printed | Should -Match 'Ns\.B\.HangsAsync'
    $paths = @(Write-StalledTestReport -ResultsDirectory $Results 6>$null)
    $paths.Count | Should -Be 2
  }

  It 'prints nothing when no module stalled' {
    Set-Content -LiteralPath (Join-Path $Results 'dotnet_1_hang.log') -Value 'not a stall report'
    $printed = & { Write-StalledTestReport -ResultsDirectory $Results } 6>&1 | Out-String
    $printed.Trim() | Should -BeNullOrEmpty
  }

  It 'prints nothing when the results directory was never created' {
    { Write-StalledTestReport -ResultsDirectory (Join-Path $Results 'missing') } | Should -Not -Throw
  }
}

Describe 'Remove-StalledTestReport' {
  It 'removes the reports an earlier run left, and nothing else' {
    $results = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $results | Out-Null
    Set-Content -LiteralPath (Join-Path $results 'A.Tests_11_stalled.log') -Value 'old'
    Set-Content -LiteralPath (Join-Path $results 'dotnet_1_hang.log') -Value 'keep'
    Remove-StalledTestReport -ResultsDirectory $results
    Test-Path -LiteralPath (Join-Path $results 'A.Tests_11_stalled.log') | Should -BeFalse
    Test-Path -LiteralPath (Join-Path $results 'dotnet_1_hang.log') | Should -BeTrue
  }

  It 'removes nothing under -WhatIf' {
    $results = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $results | Out-Null
    Set-Content -LiteralPath (Join-Path $results 'A.Tests_11_stalled.log') -Value 'old'
    Remove-StalledTestReport -ResultsDirectory $results -WhatIf
    Test-Path -LiteralPath (Join-Path $results 'A.Tests_11_stalled.log') | Should -BeTrue
  }

  It 'does nothing when the results directory was never created' {
    { Remove-StalledTestReport -ResultsDirectory (Join-Path $TestDrive 'missing') } | Should -Not -Throw
  }
}

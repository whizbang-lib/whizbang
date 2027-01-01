# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The native AOT publish of the samples (#3117): which samples it publishes, how it reads a publish, and how it holds
# the known failures to the list, so a sample that breaks fails the job and one that is fixed has to leave the list.

BeforeAll {
  . (Join-Path -Path $PSScriptRoot -ChildPath '..' -AdditionalChildPath 'Publish-SamplesAot.ps1')
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path

  function New-Verdict([string]$Project, [bool]$Passed, [string[]]$Findings = @()) {
    [pscustomobject]@{ Project = $Project; Passed = $Passed; Findings = $Findings }
  }
}

Describe 'the samples it publishes' {
  BeforeAll {
    $script:Tracked = @(& git -C $Root ls-files -- 'samples/*.csproj' 'samples/**/*.csproj')
    $script:Published = @(Get-RunnableSample)
  }

  It 'publishes the ten runnable samples' {
    # The independent count: the ten runnable samples #3117 names (four standalone, six ECommerce services).
    $Published.Count | Should -Be 10
    @($Published | Where-Object Project -Like 'samples/ECommerce/*').Count | Should -Be 6
  }

  It 'names only projects that exist' {
    $missing = @($Published | Where-Object { -not (Test-Path (Join-Path $Root $_.Project)) } | ForEach-Object Project)
    $missing | Should -BeNullOrEmpty
  }

  It 'classifies every sample project, so a new sample is published or excluded on purpose' {
    $Tracked.Count | Should -BeGreaterThan 20 -Because 'with no project found the check below would pass on nothing'
    $unclassified = @($Tracked | Where-Object { $_ -notin $Published.Project -and -not (Get-UnpublishedReason $_) })
    $unclassified | Should -BeNullOrEmpty -Because 'add a runnable sample to Get-RunnableSample, or a reason it is not published to Get-UnpublishedReason'
  }

  It 'does not exclude a project it publishes' {
    @($Published | Where-Object { Get-UnpublishedReason $_.Project }) | Should -BeNullOrEmpty
  }

  It 'excludes <project> because it is <why>' -ForEach @(
      @{ project = 'samples/ECommerce/tests/ECommerce.OrderService.Tests/ECommerce.OrderService.Tests.csproj'; why = 'a test project' }
      @{ project = 'samples/ECommerce/ECommerce.AppHost/ECommerce.AppHost.csproj'; why = 'an Aspire host' }
      @{ project = 'samples/ECommerce/ECommerce.Contracts/ECommerce.Contracts.csproj'; why = 'a library the services reference' }) {
    Get-UnpublishedReason $project | Should -Not -BeNullOrEmpty
  }

  It 'publishes the library samples as native libraries and the hosts as executables' {
    ($Published | Where-Object Project -Like '*CentralService*').Kind | Should -Be 'Executable'
    ($Published | Where-Object Project -Like '*CollectiveEvents*').Kind | Should -Be 'Library'
    @($Published | Where-Object Kind -NotIn @('Executable', 'Library')) | Should -BeNullOrEmpty
  }
}

Describe 'the native output it expects' {
  It 'is the executable for a host' {
    Get-NativeOutputName -Project 'samples/A/A.csproj' -Kind Executable | Should -Be @('A')
  }

  It 'is the shared library for a library sample, with or without the lib prefix (.NET 11 adds it on Linux)' {
    Get-NativeOutputName -Project 'samples/B/B.Sample.csproj' -Kind Library | Should -Be @('libB.Sample.so', 'B.Sample.so')
  }
}

Describe 'reading a publish' {
  It 'passes a publish that exits 0 with its native output and no trim or AOT warning' {
    $v = Get-SampleVerdict -Project p -ExitCode 0 -NativeOutputPresent $true -Output @('  p -> /out/p', 'Build succeeded.')
    $v.Passed | Should -BeTrue
    $v.Findings | Should -BeNullOrEmpty
  }

  It 'fails a publish with a <code> warning, even when it exits 0' -ForEach @(
      @{ code = 'IL2026' }, @{ code = 'IL3050' }, @{ code = 'IL2075' }, @{ code = 'IL2104' }, @{ code = 'IL3053' }) {
    $line = "/src/X.cs(1,2): warning ${code}: Using member 'Y' which has 'RequiresUnreferencedCodeAttribute' [/s/p.csproj]"
    $v = Get-SampleVerdict -Project p -ExitCode 0 -NativeOutputPresent $true -Output @($line)
    $v.Passed | Should -BeFalse
    $v.Findings | Should -Be @($line)
  }

  It 'reports a warning MSBuild repeats in its summary once' {
    $line = "/src/X.cs(1,2): warning IL3050: Z [/s/p.csproj]"
    $v = Get-SampleVerdict -Project p -ExitCode 0 -NativeOutputPresent $true -Output @($line, 'Build succeeded.', "    $line")
    @($v.Findings).Count | Should -Be 1
  }

  It 'fails a publish that exits non-zero, reporting its errors' {
    $line = "/sdk/Microsoft.NET.Publish.targets(1,2): error MSB4057: The target ""_PrepareTrimConfiguration"" does not exist in the project. [/s/p.csproj]"
    $v = Get-SampleVerdict -Project p -ExitCode 1 -NativeOutputPresent $false -Output @($line)
    $v.Passed | Should -BeFalse
    $v.Findings | Should -Contain $line
  }

  It 'fails a publish that exits non-zero with no error line, saying so' {
    $v = Get-SampleVerdict -Project p -ExitCode 3 -NativeOutputPresent $false -Output @('Killed')
    $v.Passed | Should -BeFalse
    $v.Findings | Should -Be @('dotnet publish exited 3')
  }

  It 'fails a publish that exits 0 without writing its native output' {
    $v = Get-SampleVerdict -Project p -ExitCode 0 -NativeOutputPresent $false -Output @('Build succeeded.')
    $v.Passed | Should -BeFalse
    $v.Findings | Should -Be @('no native output was written')
  }

  It 'ignores a warning that is not a trim or AOT warning' {
    $v = Get-SampleVerdict -Project p -ExitCode 0 -NativeOutputPresent $true -Output @('/x.cs(1,1): warning CS0618: obsolete [/p.csproj]')
    $v.Passed | Should -BeTrue
  }
}

Describe 'the known failures list' {
  It 'reads a project, the issue that owns it and the reason' {
    $known = @(ConvertFrom-KnownFailure -Line @('# comment', '', 'samples/A/A.csproj  #3105  EF Core is not AOT ready yet'))
    $known.Count | Should -Be 1
    $known[0].Project | Should -Be 'samples/A/A.csproj'
    $known[0].Issue | Should -Be @(3105)
    $known[0].Reason | Should -Be 'EF Core is not AOT ready yet'
  }

  It 'reads every issue an entry names, when more than one stands in the way' {
    $known = @(ConvertFrom-KnownFailure -Line @('samples/A/A.csproj #3105 #3200 EF Core; reflection in the binder'))
    $known[0].Issue | Should -Be @(3105, 3200)
    $known[0].Reason | Should -Be 'EF Core; reflection in the binder'
  }

  It 'refuses an entry that names no issue' {
    { ConvertFrom-KnownFailure -Line @('samples/A/A.csproj because') } | Should -Throw '*names no issue*'
  }

  It 'refuses an entry with no reason' {
    { ConvertFrom-KnownFailure -Line @('samples/A/A.csproj #3105') } | Should -Throw '*names no issue*'
  }

  It 'names only runnable samples in the committed list' {
    $known = @(Read-KnownFailure)
    $runnable = @(Get-RunnableSample).Project
    @($known | Where-Object Project -NotIn $runnable) | Should -BeNullOrEmpty
  }
}

Describe 'comparing the publishes with the known failures' {
  BeforeAll {
    $script:Known = @([pscustomobject]@{ Project = 'k'; Issue = @(3105, 3200); Reason = 'r' })
  }

  It 'has no problem when every sample passes and none is listed' {
    Compare-SampleVerdict -Verdict @(New-Verdict 'a' $true) -KnownFailure @() | Should -BeNullOrEmpty
  }

  It 'reports a sample that fails and is not listed' {
    $problems = @(Compare-SampleVerdict -Verdict @(New-Verdict 'a' $false @('x')) -KnownFailure @())
    $problems.Count | Should -Be 1
    $problems[0] | Should -BeLike 'a*fails*'
  }

  It 'accepts a listed sample that still fails' {
    Compare-SampleVerdict -Verdict @(New-Verdict 'k' $false @('x')) -KnownFailure $Known | Should -BeNullOrEmpty
  }

  It 'reports a listed sample that now passes, so the list shrinks' {
    $problems = @(Compare-SampleVerdict -Verdict @(New-Verdict 'k' $true) -KnownFailure $Known)
    $problems.Count | Should -Be 1
    $problems[0] | Should -BeLike 'k*now publishes*#3105, #3200*'
  }

  It 'reports a listed sample that was not published' {
    $problems = @(Compare-SampleVerdict -Verdict @(New-Verdict 'a' $true) -KnownFailure $Known)
    $problems | Should -BeLike 'k*not published*'
  }
}

Describe 'the summary' {
  It 'shows each sample with its result and its findings' {
    $text = Format-SampleSummary -Verdict @((New-Verdict 'samples/a.csproj' $true), (New-Verdict 'samples/k.csproj' $false @('warning IL3050: z'))) `
      -KnownFailure @([pscustomobject]@{ Project = 'samples/k.csproj'; Issue = @(3105, 3200); Reason = 'r' }) -Problem @()
    $text | Should -Match '\| `samples/a.csproj` \| publishes \|'
    $text | Should -Match '\| `samples/k.csproj` \| known failure \(#3105, #3200\) \|'
    $text | Should -Match 'warning IL3050: z'
  }

  It 'lists the problems that fail the job' {
    $text = Format-SampleSummary -Verdict @(New-Verdict 'a' $false @('e')) -KnownFailure @() -Problem @('a fails')
    $text | Should -Match '- a fails'
  }
}

# The samples publish takes about 45 minutes, so it runs nightly on develop rather than on every pull request, and a
# failing night alerts through one ci-nightly issue (Update-NightlyFailureIssue.ps1) instead of a red run nobody sees.
Describe 'samples-aot.yml runs nightly and alerts' {
  BeforeAll {
    $script:Workflow = Get-Content -Raw (Join-Path $Root '.github' 'workflows' 'samples-aot.yml')
    $script:Triggers = [regex]::Match($Workflow, '(?ms)^on:\s*\n(.*?)^\S').Groups[1].Value
  }

  It 'is triggered by a schedule and by dispatch' {
    $Triggers | Should -Match '(?m)^  schedule:\s*\n\s+- cron:'
    $Triggers | Should -Match '(?m)^  workflow_dispatch:'
  }

  It 'is not triggered by <event>, which would put the 45-minute publish back on every change' -ForEach @(
      @{ event = 'pull_request' }, @{ event = 'push' }, @{ event = 'merge_group' }) {
    $Triggers | Should -Not -Match "(?m)^  ${event}:"
  }

  It 'still holds the samples to the known-failures list, through the publish script' {
    $Workflow | Should -Match '\./\.github/scripts/Publish-SamplesAot\.ps1'
  }

  It 'writes the samples table where the alert job reads it' {
    $Workflow | Should -Match 'Publish-SamplesAot\.ps1 -SummaryPath artifacts/samples-aot-logs/summary\.md'
    $Workflow | Should -Match '-ReportPath samples-aot-logs/summary\.md'
  }

  It 'alerts through the nightly failure issue, on develop only, with write access to issues alone' {
    $alert = [regex]::Match($Workflow, '(?ms)^  alert:\s*\n(.*)').Groups[1].Value
    $alert | Should -Match '\./\.github/scripts/Update-NightlyFailureIssue\.ps1'
    $alert | Should -Match "github\.ref == 'refs/heads/develop'"
    $alert | Should -Match 'issues: write'
    $alert | Should -Match "needs\.publish\.result == 'failure'"
    $alert | Should -Match "needs\.publish\.result == 'success'"
  }
}

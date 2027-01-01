# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# An artifact download can stall on blob storage with no error: a merge-queue Pack job's "Download the tested build"
# hung 19 minutes, the job's 20-minute timeout canceled it, and the queue cycle was lost to one slow transfer (#2784).
# One retry was not enough: both attempts of one job stalled on one runner (#3431). So a download is one of two things.
#
# In every reusable workflow, which is where a merge-queue run downloads its build and its coverage, it is one step that
# uses .github/actions/download-artifact-retry: four short attempts, each named in the log. That step has timeout-minutes,
# more than its four attempts take, and no continue-on-error.
#
# Elsewhere (the release and publish workflows, some of whose jobs have no checkout to find the action in, and ci.yml's own
# small reports) it may still be a bounded first attempt followed by one retry:
#
#   - the first attempt has an id, its own timeout-minutes and continue-on-error: true, so a stall fails fast and the
#     job carries on;
#   - the very next step is the retry: the same pinned action with the same inputs, its own timeout-minutes, no
#     continue-on-error (a second failure fails the job), and an if that runs it only when the first attempt failed.
#
# Either way every attempt in a job fits inside the job's timeout, so a stall in each attempt still ends in a named
# failure rather than the job being canceled first.
#
# The rule covers every workflow, not a list, so a new download is checked the moment it is written.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:WorkflowDir = Join-Path $Root '.github' 'workflows'

  # The steps of a workflow in order, each with its job, the job's timeout, and the step's name, id, if, uses,
  # timeout-minutes, continue-on-error and with block. Jobs sit at two spaces under `jobs:`, their keys at four,
  # steps at six and step keys at eight.
  function script:Get-WorkflowStep([string[]]$Lines) {
    $steps = [System.Collections.Generic.List[object]]::new()
    $inJobs = $false
    $job = $null
    $current = $null
    $inWith = $false
    foreach ($line in $Lines) {
      if ($line -match '^jobs:\s*$') { $inJobs = $true; continue }
      if (-not $inJobs) { continue }
      if ($line -match '^\S') { break }
      if ($line -match '^  ([A-Za-z0-9_-]+):\s*(#.*)?$') {
        $current = $null
        $job = [pscustomobject]@{ Name = $Matches[1]; Timeout = $null }
        continue
      }
      if ($null -eq $job) { continue }
      if ($line -match '^    timeout-minutes:\s*(\d+)\s*(#.*)?$') { $job.Timeout = [int]$Matches[1]; continue }
      if ($line -match '^      - (.*)$') {
        $current = [pscustomobject]@{
          Job = $job; Index = $steps.Count; Name = ''; Id = ''; If = ''; Uses = ''; Timeout = $null
          ContinueOnError = $false; With = [System.Collections.Generic.List[string]]::new()
        }
        $steps.Add($current)
        $line = "        $($Matches[1])"
        $inWith = $false
      }
      elseif ($line -match '^\s{0,7}\S') { $inWith = $false; if ($line -match '^\s{0,5}\S') { $current = $null }; continue }
      if (-not $current) { continue }
      if ($inWith -and $line -match '^ {10,}\S') { $current.With.Add($line.Trim()); continue }
      $inWith = $false
      if ($line -match '^        name:\s*(.+?)\s*$') { $current.Name = $Matches[1] }
      elseif ($line -match '^        id:\s*(\S+)') { $current.Id = $Matches[1] }
      elseif ($line -match '^        if:\s*(.+?)\s*$') { $current.If = $Matches[1] }
      elseif ($line -match '^        uses:\s*(\S+)') { $current.Uses = $Matches[1] }
      elseif ($line -match '^        timeout-minutes:\s*(\d+)') { $current.Timeout = [int]$Matches[1] }
      elseif ($line -match '^        continue-on-error:\s*true\b') { $current.ContinueOnError = $true }
      elseif ($line -match '^        with:\s*$') { $inWith = $true }
    }
    , $steps
  }

  # Why a workflow's artifact downloads are not a bounded first attempt plus one guarded retry, or nothing.
  function script:Get-DownloadProblem([string]$Workflow, [string[]]$Lines) {
    $steps = Get-WorkflowStep $Lines
    $isDownload = { param($s) $s.Uses -like 'actions/download-artifact@*' }
    $isRetrying = { param($s) $s.Uses -like './*/actions/download-artifact-retry' }
    $retries = [System.Collections.Generic.HashSet[int]]::new()
    $budget = @{}
    foreach ($step in $steps) {
      if (& $isRetrying $step) {
        $where = "$Workflow/$($step.Job.Name)/$($step.Name)"
        $minutes = ($step.With | Where-Object { $_ -match '^attempt-minutes:' }) -replace '\D' | Select-Object -First 1
        $needed = $ActionAttempts * [int]($minutes ? $minutes : $ActionMinutes)
        if ([int]$step.Timeout -le $needed) { "${where}: its timeout-minutes is $([int]$step.Timeout), not more than the $needed its $ActionAttempts attempts may take" }
        if ($step.ContinueOnError) { "${where}: it has continue-on-error, so four failures would pass silently" }
        $budget[$step.Job] = [int]$budget[$step.Job] + [int]$step.Timeout
        continue
      }
      if ((& $isDownload $step) -and $Workflow -like 'reusable-*') {
        "$Workflow/$($step.Job.Name)/$($step.Name): it downloads by itself; use ./.github/actions/download-artifact-retry"
        continue
      }
      if (-not (& $isDownload $step) -or $retries.Contains($step.Index)) { continue }
      $where = "$Workflow/$($step.Job.Name)/$($step.Name)"
      if (-not $step.Id) { "${where}: the first attempt has no id for the retry to test"; continue }
      if (-not $step.Timeout) { "${where}: the first attempt has no timeout-minutes, so a stall eats the job timeout" }
      if (-not $step.ContinueOnError) { "${where}: the first attempt lacks continue-on-error: true, so a stall fails the job without a retry" }
      $next = if ($step.Index + 1 -lt $steps.Count) { $steps[$step.Index + 1] }
      if (-not $next -or $next.Job -ne $step.Job -or -not (& $isDownload $next)) { "${where}: no retry step follows the first attempt"; continue }
      [void]$retries.Add($next.Index)
      if ($next.Uses -ne $step.Uses) { "${where}: the retry uses $($next.Uses), not the first attempt's $($step.Uses)" }
      if (($next.With -join "`n") -ne ($step.With -join "`n")) { "${where}: the retry's inputs differ from the first attempt's" }
      if (-not $next.Timeout) { "${where}: the retry has no timeout-minutes" }
      if ($next.ContinueOnError) { "${where}: the retry has continue-on-error, so a second failure would pass silently" }
      if ($next.If -notmatch "steps\.$([regex]::Escape($step.Id))\.outcome\s*==\s*'failure'") {
        "${where}: the retry does not run only when steps.$($step.Id).outcome == 'failure'"
      }
      $budget[$step.Job] = [int]$budget[$step.Job] + [int]$step.Timeout + [int]$next.Timeout
    }
    foreach ($job in $budget.Keys) {
      if ($job.Timeout -and $budget[$job] -ge $job.Timeout) {
        "$Workflow/$($job.Name): its download attempts total $($budget[$job]) minutes, not less than the job's $($job.Timeout)"
      }
    }
  }

  # The composite action: its lines, its steps that download, and what it promises a caller.
  $script:ActionLines = [string[]](Get-Content -LiteralPath (Join-Path $Root '.github' 'actions' 'download-artifact-retry' 'action.yml'))
  $script:ActionAttempts = 4
  $script:ActionMinutes = 3

  $script:Workflows = @(Get-ChildItem -LiteralPath $WorkflowDir -Filter '*.yml' | ForEach-Object {
      [pscustomobject]@{ Name = $_.Name; Lines = [string[]](Get-Content -LiteralPath $_.FullName) }
    })
}

Describe 'Artifact downloads in the workflows' {
  It 'finds the downloads of the build in the Pack job and every suite, so the rule below is not vacuous' {
    $uses = foreach ($workflow in $Workflows | Where-Object Name -match '^reusable-(pack|test-.+)\.yml$') {
      (Get-WorkflowStep $workflow.Lines).Uses -like './*/actions/download-artifact-retry' | Select-Object -First 1
    }
    @($uses).Count | Should -Be 9
  }

  It 'makes every download the retrying action, or a bounded first attempt and one guarded retry, within the job timeout' {
    $problems = @($Workflows | ForEach-Object { Get-DownloadProblem $_.Name $_.Lines })
    $problems | Should -BeNullOrEmpty -Because ($problems -join '; ')
  }
}

Describe 'The retrying download action' {
  BeforeAll {
    # The action's steps as text, each from its "- name:" to the next.
    $script:ActionSteps = @(($ActionLines -join "`n") -split '(?m)^    - ' | Select-Object -Skip 1)
    $script:Downloads = @($ActionSteps | Where-Object { $_ -match 'uses: actions/download-artifact@' })
  }

  It 'makes as many attempts, of as many minutes, as the callers are checked against' {
    $Downloads.Count | Should -Be $ActionAttempts
    ($ActionLines -join "`n") | Should -Match "(?s)attempt-minutes:.*?default: '$ActionMinutes'"
  }

  It 'makes every attempt the same download, at one pin' {
    $same = $Downloads | ForEach-Object { $_.Substring($_.IndexOf('continue-on-error')).Trim() } | Sort-Object -Unique
    @($same).Count | Should -Be 1
    $same | Should -Match 'uses: actions/download-artifact@[0-9a-f]{40} # v'
  }

  It 'lets every attempt fail, and runs each after the first only when the one before it failed' {
    for ($n = 1; $n -le $ActionAttempts; $n++) {
      $Downloads[$n - 1] | Should -Match "(?m)^      id: attempt-$n$"
      $Downloads[$n - 1] | Should -Match '(?m)^      continue-on-error: true$'
      if ($n -gt 1) { $Downloads[$n - 1] | Should -Match "(?m)^      if: steps\.attempt-$($n - 1)\.outcome == 'failure'$" }
    }
  }

  It 'limits each attempt right before it, under the same condition' {
    foreach ($download in $Downloads) {
      $limit = $ActionSteps[$ActionSteps.IndexOf($download) - 1]
      $limit | Should -Match 'Limit-ArtifactDownload\.ps1'
      ([regex]::Match($limit, '(?m)^      if: .*$').Value) | Should -Be ([regex]::Match($download, '(?m)^      if: .*$').Value)
    }
  }

  It 'ends with the report that fails the step when no attempt succeeded' {
    $ActionSteps[-1] | Should -Match '(?m)^      if: always\(\)$'
    $ActionSteps[-1] | Should -Match '-Outcome \$env:OUTCOME'
    $ActionSteps[-1] | Should -Not -Match 'continue-on-error'
  }

  It 'gives no step timeout-minutes, which a composite action may not have' {
    $ActionSteps | Should -Not -Match '(?m)^\s+timeout-minutes:'
  }
}

Describe 'Get-DownloadProblem' {
  BeforeAll {
    function script:New-Workflow([int]$JobTimeout, [string[]]$Steps) {
      $head = "jobs:`n  pack:`n    runs-on: ubuntu-latest`n    timeout-minutes: $JobTimeout`n    steps:"
      [string[]](($head, ($Steps -join "`n")) -join "`n" -split "`n")
    }
    function script:New-Attempt(
      [string]$Id = 'download', [string]$Timeout = '5', [bool]$ContinueOnError = $true,
      [string]$If = '', [string]$Name = 'x', [string]$Uses = 'actions/download-artifact@abc # v8'
    ) {
      $lines = @("      - name: Download $Name")
      if ($Id) { $lines += "        id: $Id" }
      if ($If) { $lines += "        if: $If" }
      if ($Timeout) { $lines += "        timeout-minutes: $Timeout" }
      if ($ContinueOnError) { $lines += '        continue-on-error: true' }
      $lines += "        uses: $Uses", '        with:', "          name: $Name"
      $lines -join "`n"
    }
    $script:Retry = New-Attempt -Id '' -ContinueOnError $false -If "steps.download.outcome == 'failure'"
    $script:Pack = "      - name: Pack`n        run: dotnet pack"
  }

  It 'accepts a bounded first attempt followed by a guarded retry' {
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $Retry, $Pack) | Should -BeNullOrEmpty
  }

  It 'accepts a retry guarded with the first attempt''s own condition as well' {
    $retry = New-Attempt -Id '' -ContinueOnError $false -If "inputs.a != '' && steps.download.outcome == 'failure'"
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt -If "inputs.a != ''"), $retry) | Should -BeNullOrEmpty
  }

  It 'names a download with no retry' {
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $Pack) | Should -Match 'no retry step follows'
  }

  It 'names a first attempt with no id' {
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt -Id ''), $Retry) | Should -Match 'has no id'
  }

  It 'names a first attempt with no timeout' {
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt -Timeout ''), $Retry) | Should -Match 'first attempt has no timeout-minutes'
  }

  It 'names a first attempt that does not continue on error' {
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt -ContinueOnError $false), $Retry) | Should -Match 'lacks continue-on-error'
  }

  It 'names a retry with no timeout' {
    $retry = New-Attempt -Id '' -Timeout '' -ContinueOnError $false -If "steps.download.outcome == 'failure'"
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $retry) | Should -Match 'retry has no timeout-minutes'
  }

  It 'names a retry that continues on error' {
    $retry = New-Attempt -Id '' -If "steps.download.outcome == 'failure'"
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $retry) | Should -Match 'retry has continue-on-error'
  }

  It 'names a retry that runs whatever the first attempt did' {
    $retry = New-Attempt -Id '' -ContinueOnError $false -If "inputs.a != ''"
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $retry) | Should -Match "only when steps.download.outcome == 'failure'"
  }

  It 'names a retry of a different artifact' {
    $retry = New-Attempt -Id '' -ContinueOnError $false -If "steps.download.outcome == 'failure'" -Name 'y'
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $retry) | Should -Match 'inputs differ'
  }

  It 'names a retry that uses a different pin' {
    $retry = New-Attempt -Id '' -ContinueOnError $false -If "steps.download.outcome == 'failure'" -Uses 'actions/download-artifact@def # v8'
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $retry) | Should -Match 'not the first attempt'
  }

  It 'names a job whose download attempts do not fit inside its timeout' {
    Get-DownloadProblem 'w.yml' (New-Workflow 10 (New-Attempt), $Retry) | Should -Match 'total 10 minutes, not less than the job''s 10'
  }

  It 'counts every download in a job against its timeout' {
    $second = New-Attempt -Id 'second' -Name 'y'
    $secondRetry = New-Attempt -Id '' -ContinueOnError $false -If "steps.second.outcome == 'failure'" -Name 'y'
    Get-DownloadProblem 'w.yml' (New-Workflow 20 (New-Attempt), $Retry, $second, $secondRetry) | Should -Match 'total 20 minutes'
  }

  It 'accepts the retrying action with more minutes than its attempts take' {
    $step = "      - name: Download x`n        timeout-minutes: 14`n        uses: ./.github/actions/download-artifact-retry`n        with:`n          name: x"
    Get-DownloadProblem 'w.yml' (New-Workflow 20 $step) | Should -BeNullOrEmpty
    Get-DownloadProblem 'w.yml' (New-Workflow 14 $step) | Should -Match 'total 14 minutes, not less than the job''s 14'
  }

  It 'names a retrying action whose attempts do not fit in its own timeout' {
    $step = "      - name: Download x`n        timeout-minutes: 14`n        uses: ./.github/actions/download-artifact-retry`n        with:`n          name: x`n          attempt-minutes: 5"
    Get-DownloadProblem 'w.yml' (New-Workflow 60 $step) | Should -Match 'timeout-minutes is 14, not more than the 20'
    $step = "      - name: Download x`n        uses: ./.github/actions/download-artifact-retry"
    Get-DownloadProblem 'w.yml' (New-Workflow 60 $step) | Should -Match 'timeout-minutes is 0'
  }

  It 'names a retrying action that continues on error' {
    $step = "      - name: Download x`n        timeout-minutes: 14`n        continue-on-error: true`n        uses: ./.github/actions/download-artifact-retry"
    Get-DownloadProblem 'w.yml' (New-Workflow 60 $step) | Should -Match 'continue-on-error, so four failures'
  }

  It 'names a reusable workflow that downloads by itself' {
    Get-DownloadProblem 'reusable-x.yml' (New-Workflow 20 (New-Attempt), $Retry) | Should -Match 'use ./.github/actions/download-artifact-retry'
  }

  It 'ignores a workflow with no downloads' {
    Get-DownloadProblem 'w.yml' (New-Workflow 20 $Pack) | Should -BeNullOrEmpty
  }
}

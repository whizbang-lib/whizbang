# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The small jobs of a merge queue run survive one runner that cannot reach GitHub (#3487).
#
# A gate that passed every check once lost its pull request a whole queue cycle because its runner had no route to
# github.com: a retry on that runner does not help, and a queue run is never re-run. So each small gate of the queue
# reports the verdict its check reached, and one that reached none is checked again by a job on another runner:
#
#   - the checkout has its own limit, shorter than the job's, so a runner with no route is given up within minutes;
#   - the job continues on error in the merge queue only: on a pull request a failed gate is re-run by hand or by
#     pr-intake.yml, which reads the job's result;
#   - its verdict output is the check step's own outcome, so "never reached the check" and "the check failed" differ;
#   - the second job runs only the checks that reached no verdict, with the same script and arguments;
#   - Test-CiResult.ps1 passes a gate only on a success from one of the two, and fails it on a failure from either.
#
# Every job that runs in the queue without a second runner is named below with the reason, so a new one is a decision.

BeforeDiscovery {
  $script:GateCases = @(
    @{ gate = 'linked-issue'; script = 'Test-LinkedIssue.ps1' }
    @{ gate = 'pipeline-owner'; script = 'Test-PipelineOwner.ps1' }
    @{ gate = 'pr-type'; script = 'Test-PullRequestType.ps1' }
    @{ gate = 'license-headers'; script = '' }
  )
}

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Ci = (Get-Content -Raw -LiteralPath (Join-Path $Root '.github' 'workflows' 'ci.yml')) -replace "`r`n", "`n"

  # One job's text without its comments: from its key at two spaces to the next job's.
  function script:Get-Job([string]$Name) {
    $match = [regex]::Match($Ci, "(?ms)^  $([regex]::Escape($Name)):\n(.*?)(?=^  [A-Za-z0-9_-]+:\n|\z)")
    if (-not $match.Success) { throw "ci.yml has no job '$Name'." }
    ($match.Groups[1].Value -split "`n" | Where-Object { $_ -notmatch '^\s*#' }) -join "`n"
  }

  # The job's steps, each from its dash to the next.
  function script:Get-Step([string]$Job) { @((Get-Job $Job) -split '(?m)^      - ' | Select-Object -Skip 1) }

  # The step of a job with an id.
  function script:Get-StepById([string]$Job, [string]$Id) {
    $found = @(Get-Step $Job | Where-Object { $_ -match "(?m)^\s+id: $([regex]::Escape($Id))$" })
    $found.Count | Should -Be 1 -Because "$Job has one step with id $Id"
    $found[0]
  }

  # A step's script, one line per line, unindented.
  function script:Get-StepScript([string]$Step) {
    $match = [regex]::Match($Step, '(?ms)^        run: \|\n(.*)\z')
    (($match.Groups[1].Value -split "`n" | ForEach-Object { $_.Trim() }) -ne '') -join "`n"
  }

  # A job-level key's value.
  function script:Get-JobKey([string]$Job, [string]$Key) { [regex]::Match((Get-Job $Job), "(?m)^    ${Key}: *(.*)$").Groups[1].Value.Trim() }
}

Describe 'The first runner of <gate>' -ForEach $GateCases {
  It 'gives up a checkout that cannot reach GitHub well before the job''s limit' {
    $checkouts = @(Get-Step $gate | Where-Object { $_ -match 'uses: actions/checkout@' })
    $checkouts | Should -Not -BeNullOrEmpty
    foreach ($step in $checkouts) {
      $limit = [int][regex]::Match($step, '(?m)^        timeout-minutes: (\d+)$').Groups[1].Value
      $limit | Should -BeGreaterThan 0
      $limit | Should -BeLessThan ([int](Get-JobKey $gate 'timeout-minutes'))
    }
  }

  It 'continues on error in the merge queue only, where no failed job is ever re-run' {
    Get-JobKey $gate 'continue-on-error' | Should -Be "`${{ github.event_name == 'merge_group' }}"
  }

  It 'reports the outcome of the check itself, which no step turns into a success' {
    Get-Job $gate | Should -Match '(?m)^      verdict: \$\{\{ steps\.check\.outcome \}\}$'
    Get-StepById $gate 'check' | Should -Not -Match 'continue-on-error'
  }
}

Describe 'The second runner of <gate>' -ForEach $GateCases {
  It 'runs only when the first reached no verdict' {
    $unsettled = "!contains(fromJSON('[""success"", ""failure""]'), needs.$gate.outputs.verdict)"
    (Get-Job 'queue-gates-second') | Should -Match ('(?s)\n    if: .*' + [regex]::Escape($unsettled) + '.*\n    runs-on:')
    Get-StepById 'queue-gates-second' $gate | Should -Match ('(?m)^        if: \$\{\{ !cancelled\(\) && ' + [regex]::Escape($unsettled) + ' \}\}$')  # review-checks:allow: cancelled() is GitHub's function name
  }

  It 'reports the outcome of the check itself' {
    Get-Job 'queue-gates-second' | Should -Match "(?m)^      ${gate}: \`$\{\{ steps\.$gate\.outcome \}\}$"
    Get-StepById 'queue-gates-second' $gate | Should -Not -Match 'continue-on-error'
  }

  It 'makes the same check as the first runner' {
    $first = Get-StepScript (Get-StepById $gate 'check')
    $second = Get-StepScript (Get-StepById 'queue-gates-second' $gate)
    $first | Should -Not -BeNullOrEmpty
    # The base branch's scripts, which judge a pipeline change, are beside the queue commit's there.
    $second.Replace('base-branch/.github/', '.github/') | Should -Be $first
  }

  It 'fails rather than passing when no pull request was named' -Skip:(-not $script) {
    Get-StepScript (Get-StepById $gate 'check') | Should -Match '(?m)^if \[ -z "\$PRS" \]; then echo "::error::.*"; exit 1; fi$'
  }
}

Describe 'The second runners as a whole' {
  It 'runs them only in the merge queue' {
    Get-Job 'queue-prs-second' | Should -Match "(?s)\n?    if: .*github\.event_name == 'merge_group'"
    Get-Job 'queue-gates-second' | Should -Match "(?s)\n    if: .*github\.event_name == 'merge_group'"
  }

  It 'never lets a second failure pass: no <job> step or job continues on error' -ForEach @(@{ job = 'queue-prs-second' }, @{ job = 'queue-gates-second' }) {
    Get-Job $job | Should -Not -Match 'continue-on-error'
  }

  It 'judges a pipeline change by the base branch''s scripts there too' {
    Get-StepById 'queue-gates-second' 'pipeline-owner' | Should -Match 'base-branch/\.github/scripts/Test-PipelineOwner\.ps1'
    $base = @(Get-Step 'queue-gates-second' | Where-Object { $_ -match '(?m)^          path: base-branch$' })
    $base.Count | Should -Be 1
    $base[0] | Should -Match '(?m)^          ref: \$\{\{ github\.event\.merge_group\.base_sha \}\}$'
  }

  It 'lists the group again only when the first runner named no pull request, the same way' {
    Get-Job 'queue-prs-second' | Should -Match "needs\.queue-prs\.outputs\.numbers == ''"
    $command = { param($job) (Get-StepById $job 'group') -replace '(?s)^.*?\n        id: group\n', '' -replace "(?m)^        if: .*\n", '' }
    (& $command 'queue-prs-second') | Should -Be (& $command 'queue-prs')
  }

  It 'gives the group to every job that reads it, whichever runner listed it' {
    $reads = [regex]::Matches($Ci, 'needs\.queue-prs\.outputs\.(\w[\w-]*)')
    $reads.Count | Should -BeGreaterThan 5
    foreach ($job in @('linked-issue', 'pipeline-owner', 'pr-type', 'queue-gates-second', 'quality-build', 'queue-quality')) {
      Get-JobKey $job 'needs' | Should -Match '\bqueue-prs-second\b' -Because "$job reads the group"
      foreach ($read in [regex]::Matches((Get-Job $job), 'needs\.queue-prs\.outputs\.(\w[\w-]*)(.{0,60})')) {
        $read.Groups[2].Value | Should -Match ('^ \|\| needs\.queue-prs-second\.outputs\.' + [regex]::Escape($read.Groups[1].Value) + '\b') -Because "$job reads $($read.Value)"
      }
    }
  }

  It 'is what the required gate reads' {
    $needs = Get-JobKey 'ci-result' 'needs'
    foreach ($job in @('queue-prs', 'queue-prs-second', 'queue-gates-second', 'linked-issue', 'pipeline-owner', 'pr-type', 'license-headers')) {
      $needs | Should -Match "\b$job\b"
    }
  }
}

Describe 'Plan · Reuse the PR''s results on a runner that cannot reach GitHub' {
  It 'answers "run everything" instead of failing the run' {
    $checkout = @(Get-Step 'ff-validated' | Where-Object { $_ -match 'uses: actions/checkout@' })[0]
    $checkout | Should -Match '(?m)^        id: checkout$'
    $checkout | Should -Match '(?m)^        continue-on-error: true$'
    $checkout | Should -Match '(?m)^        timeout-minutes: [1-3]$'
    Get-StepById 'ff-validated' 'check' | Should -Match "(?m)^        if: steps\.checkout\.outcome == 'success'$"
    Get-JobKey 'ff-validated' 'continue-on-error' | Should -Be 'true'
  }
}

Describe 'Every job of a merge queue run with a short limit' {
  It 'has a second runner, or a reason here not to need one' {
    # Each has a limit of five minutes or less, so a runner with no route to GitHub ends it at its limit.
    $known = @{
      'pick-runner'     = 'continues on error: every job then runs on a GitHub-hosted runner'
      'ff-validated'    = 'continues on error: the full matrix then runs'
      'queue-prs'       = 'queue-prs-second'
      'queue-prs-second' = 'is a second runner'
      'linked-issue'    = 'queue-gates-second'
      'pipeline-owner'  = 'queue-gates-second'
      'pr-type'         = 'queue-gates-second'
      'license-headers' = 'queue-gates-second'
      'queue-validated' = 'develop pushes only'
      'release-pr'      = 'release pull requests and main pushes only'
      'dco'             = 'pull requests only'
      'dependency-review' = 'pull requests only'
      'review-checks'   = 'pull requests only'
      'alpha-floor'     = 'develop pushes only'
    }
    $short = foreach ($match in [regex]::Matches($Ci.Substring($Ci.IndexOf("`njobs:`n")), '(?m)^  ([A-Za-z0-9_-]+):$')) {
      $name = $match.Groups[1].Value
      $limit = Get-JobKey $name 'timeout-minutes'
      if ($limit -match '^\d+$' -and [int]$limit -le 5) { $name }
    }
    $short | Should -Not -BeNullOrEmpty
    @($short | Where-Object { -not $known.ContainsKey($_) }) | Should -BeNullOrEmpty
    foreach ($name in $known.Keys | Where-Object { $known[$_] -match 'only$' }) {
      (Get-Job $name) | Should -Not -Match "(?s)\n?    if: [^\n]*merge_group" -Because "$name does not run in the queue"
    }
  }
}

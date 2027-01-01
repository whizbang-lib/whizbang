# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

BeforeAll {
  . (Join-Path -Path $PSScriptRoot -ChildPath '..' -AdditionalChildPath 'Test-CiResult.ps1') -Needs '{}' -EventName x

  $script:QueueGates = @('linked-issue', 'pipeline-owner', 'pr-type', 'license-headers')

  # A run where every job the gate looks at succeeded, with no reuse. Tests override from here.
  function Get-GreenNeed {
    $needs = @{}
    foreach ($job in @('changes', 'format', 'build', 'analyzers', 'unit-tests', 'component-tests', 'postgres-integration', 'inmemory-integration',
        'rabbitmq-integration', 'servicebus-integration', 'azureblob-integration', 'general-integration', 'native-aot', 'native-aot-graphql', 'quality', 'pack')) {
      $needs[$job] = @{ result = 'success'; outputs = @{} }
    }
    $needs['changes'].outputs = @{ code = 'true'; 'native-aot' = 'true'; 'native-aot-graphql' = 'true' }
    foreach ($job in @('release-pr', 'ff-validated', 'queue-validated', 'verify-rebuild', 'reupload-reports', 'queue-quality')) {
      $needs[$job] = @{ result = 'skipped'; outputs = @{} }
    }
    # The small jobs the merge queue gives a second runner (#3487): each settled on its first one.
    $needs['queue-prs'] = @{ result = 'success'; outputs = @{ numbers = '11 12' } }
    foreach ($job in $QueueGates) { $needs[$job] = @{ result = 'success'; outputs = @{ verdict = 'success' } } }
    foreach ($job in @('queue-prs-second', 'queue-gates-second')) { $needs[$job] = @{ result = 'skipped'; outputs = @{} } }
    return $needs
  }

  function Skip-Job([hashtable]$needs, [string[]]$jobs) {
    foreach ($job in $jobs) { $needs[$job].result = 'skipped' }
  }

  $script:AllSuites = @('unit-tests', 'component-tests', 'postgres-integration', 'inmemory-integration', 'rabbitmq-integration',
    'servicebus-integration', 'azureblob-integration', 'general-integration')
}

Describe 'tested here' {
  It 'passes when build, every suite and Quality are green' {
    $v = Get-CiVerdict -NeedsTable (Get-GreenNeed) -EventName pull_request
    $v.Path | Should -Be 'tested here'
    $v.Pass | Should -BeTrue
  }

  It 'fails when <suite> is skipped with nothing proving the tree was tested elsewhere' -ForEach @(
      @{ suite = 'unit-tests' }, @{ suite = 'component-tests' }, @{ suite = 'postgres-integration' }, @{ suite = 'inmemory-integration' },
      @{ suite = 'rabbitmq-integration' }, @{ suite = 'servicebus-integration' }, @{ suite = 'azureblob-integration' }, @{ suite = 'general-integration' }) {
    $n = Get-GreenNeed; Skip-Job $n @($suite)
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain "$suite is skipped, but nothing proves this tree was tested anywhere else"
  }

  It 'fails when a suite is missing from the needs (renamed in the workflow only)' {
    $n = Get-GreenNeed; $n.Remove('azureblob-integration')
    (Get-CiVerdict -NeedsTable $n -EventName push).Pass | Should -BeFalse
  }

  It 'fails when build and every suite are skipped on a code change (the #905 shape)' {
    $n = Get-GreenNeed; Skip-Job $n (@('build') + $AllSuites)
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request
    $v.Pass | Should -BeFalse
    $v.Problems.Count | Should -Be (1 + $AllSuites.Count) -Because 'the build and every suite are each reported'
  }

  It 'fails when the analyzers did not run with nothing proving the tree was analyzed elsewhere' {
    # Compile builds with the analyzers off (#2068), so Build - Analyzers is the only analyzer gate.
    $n = Get-GreenNeed; Skip-Job $n @('analyzers')
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -Actor someone
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain 'analyzers is skipped, but nothing proves this tree was tested anywhere else'
  }

  It 'requires the analyzers on a Dependabot PR too, which skips only Quality' {
    $n = Get-GreenNeed; Skip-Job $n @('quality', 'analyzers')
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -Actor 'dependabot[bot]').Pass | Should -BeFalse
  }

  It 'fails when Quality is skipped on an ordinary PR' {
    $n = Get-GreenNeed; Skip-Job $n @('quality')
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -Actor someone).Pass | Should -BeFalse
  }

  It 'passes a Dependabot PR whose Quality is skipped (no Sonar secrets by design)' {
    $n = Get-GreenNeed; Skip-Job $n @('quality')
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -Actor 'dependabot[bot]').Pass | Should -BeTrue
  }

  It 'fails on any failed or canceled job, even one outside the evidence' {
    $n = Get-GreenNeed; $n['pack'].result = 'cancelled'
    $v = Get-CiVerdict -NeedsTable $n -EventName push
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain 'pack cancelled'
  }

  It 'reports a failed suite once, as a failure' {
    $n = Get-GreenNeed; $n['unit-tests'].result = 'failure'
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request
    $v.Problems | Should -Be @('unit-tests failure')
  }

  It 'treats a manual dispatch as tested here even when the change detector says docs-only' {
    $n = Get-GreenNeed; $n['changes'].outputs.code = 'false'; Skip-Job $n $AllSuites
    $v = Get-CiVerdict -NeedsTable $n -EventName workflow_dispatch
    $v.Path | Should -Be 'tested here'
    $v.Pass | Should -BeFalse
  }
}

Describe 'tested here, in the merge queue (#2070)' {
  # The queue reports the quality gate to each pull request in its group from queue-quality; quality itself
  # does not run there.
  It 'passes when queue-quality is green and quality skipped' {
    $n = Get-GreenNeed; Skip-Job $n @('quality'); $n['queue-quality'].result = 'success'
    $v = Get-CiVerdict -NeedsTable $n -EventName merge_group
    $v.Path | Should -Be 'tested here'
    $v.Pass | Should -BeTrue
  }

  It 'fails when queue-quality did not run' {
    $n = Get-GreenNeed; Skip-Job $n @('quality')
    $v = Get-CiVerdict -NeedsTable $n -EventName merge_group
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain 'queue-quality is skipped, but nothing proves this tree was tested anywhere else'
  }

  It 'fails when one pull request''s leg failed' {
    $n = Get-GreenNeed; Skip-Job $n @('quality'); $n['queue-quality'].result = 'failure'
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -Contain 'queue-quality failure'
  }
}

Describe 'pr-fast: a pull request into develop (#2070)' {
  # A pull request into develop runs the fast gates; the integration suites, Quality and pack run once, in the
  # merge queue, which every change into develop passes through.
  BeforeEach {
    $script:n = Get-GreenNeed
    Skip-Job $n @('quality', 'pack', 'postgres-integration', 'inmemory-integration', 'rabbitmq-integration',
      'servicebus-integration', 'azureblob-integration', 'general-integration')
  }

  It 'passes with build, the analyzers, the unit and component suites green and the rest left to the queue' {
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop -Actor someone
    $v.Path | Should -Be 'pr-fast'
    $v.Pass | Should -BeTrue
  }

  It 'fails when <job> did not run' -ForEach @(@{ job = 'build' }, @{ job = 'analyzers' }, @{ job = 'unit-tests' }, @{ job = 'component-tests' }) {
    Skip-Job $n @($job)
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain "$job is skipped, but a pull request into develop runs the fast gates itself"
  }

  It 'still fails on a failed job the queue would also run' {
    $n['postgres-integration'].result = 'failure'
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop).Problems | Should -Contain 'postgres-integration failure'
  }

  It 'is not taken by a pull request into <base>, which has no merge queue' -ForEach @(@{ base = 'main' }, @{ base = 'release/v1.2.3' }, @{ base = '' }) {
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef $base -Actor someone
    $v.Path | Should -Be 'tested here'
    $v.Pass | Should -BeFalse
  }

  It 'leaves a docs-only pull request into develop on the docs-only path' {
    $n['changes'].outputs.code = 'false'; Skip-Job $n @('build', 'analyzers', 'unit-tests', 'component-tests')
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop).Path | Should -Be 'docs-only'
  }
}

Describe 'docs-only' {
  It 'passes a <event> with only inert paths and nothing built' -ForEach @(@{ event = 'push' }, @{ event = 'pull_request' }) {
    $n = Get-GreenNeed; $n['changes'].outputs.code = 'false'; Skip-Job $n (@('build', 'quality', 'pack') + $AllSuites)
    $v = Get-CiVerdict -NeedsTable $n -EventName $event
    $v.Path | Should -Be 'docs-only'
    $v.Pass | Should -BeTrue
  }

  It 'is not claimed when the change detector itself did not succeed' {
    $n = Get-GreenNeed; $n['changes'].result = 'skipped'; $n['changes'].outputs = @{}; Skip-Job $n (@('build') + $AllSuites)
    $v = Get-CiVerdict -NeedsTable $n -EventName push
    $v.Path | Should -Be 'tested here'
    $v.Pass | Should -BeFalse
  }

  It 'is not claimed by a merge queue run' {
    $n = Get-GreenNeed; $n['changes'].outputs.code = 'false'; Skip-Job $n $AllSuites
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Path | Should -Be 'tested here'
  }
}

Describe 'reused (queue-validated)' {
  BeforeEach {
    $script:n = Get-GreenNeed
    $n['queue-validated'] = @{ result = 'success'; outputs = @{ validated = 'true' } }
    $n['verify-rebuild'].result = 'success'
    $n['reupload-reports'].result = 'success'
    Skip-Job $n (@('quality', 'analyzers') + $AllSuites)
  }

  It 'passes when build, verify-rebuild and reupload-reports are green' {
    $v = Get-CiVerdict -NeedsTable $n -EventName push
    $v.Path | Should -Be 'reused'
    $v.Pass | Should -BeTrue
  }

  It 'fails when <job> did not run' -ForEach @(@{ job = 'build' }, @{ job = 'verify-rebuild' }, @{ job = 'reupload-reports' }) {
    Skip-Job $n @($job)
    (Get-CiVerdict -NeedsTable $n -EventName push).Pass | Should -BeFalse
  }

  # A docs-only merge reaches develop on this path too: the queue validated its tree, and the change
  # detector found no code, so the build is skipped by design. Requiring it failed every such merge.
  It 'passes a docs-only push whose build was skipped because nothing needed building' {
    $n['changes'].outputs.code = 'false'; Skip-Job $n @('build', 'pack')
    $v = Get-CiVerdict -NeedsTable $n -EventName push
    $v.Path | Should -Be 'reused'
    $v.Pass | Should -BeTrue
  }

  It 'still fails a docs-only push when <job> did not run' -ForEach @(@{ job = 'verify-rebuild' }, @{ job = 'reupload-reports' }) {
    $n['changes'].outputs.code = 'false'; Skip-Job $n @('build', $job)
    (Get-CiVerdict -NeedsTable $n -EventName push).Pass | Should -BeFalse
  }
}

Describe 'fast-forward (ff-validated)' {
  It 'passes a queue run whose tree the PR run already covered' {
    $n = Get-GreenNeed
    $n['ff-validated'] = @{ result = 'success'; outputs = @{ skip = 'true' } }
    Skip-Job $n (@('format', 'build', 'analyzers', 'quality') + $AllSuites)
    $v = Get-CiVerdict -NeedsTable $n -EventName merge_group
    $v.Path | Should -Be 'fast-forward'
    $v.Pass | Should -BeTrue
  }

  It 'runs the full rules when ff-validated said skip=false' {
    $n = Get-GreenNeed
    $n['ff-validated'] = @{ result = 'success'; outputs = @{ skip = 'false' } }
    Skip-Job $n $AllSuites
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Pass | Should -BeFalse
  }
}

Describe 'yielded (release-pr)' {
  BeforeEach {
    $script:n = Get-GreenNeed
    $n['release-pr'] = @{ result = 'success'; outputs = @{ skip = 'true'; 'coverage-run-id' = '123' } }
    Skip-Job $n (@('format', 'build', 'pack') + $AllSuites)
  }

  It 'passes when the run it yielded to ended its gate green and Quality is green here' {
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -CoveringGate success
    $v.Path | Should -Be 'yielded'
    $v.Pass | Should -BeTrue
  }

  It 'fails when the yielded-to run''s gate ended <gate>' -ForEach @(
      @{ gate = 'failure' }, @{ gate = 'cancelled' }, @{ gate = 'skipped' }, @{ gate = 'absent' },
      @{ gate = 'still running after 90 minutes' }, @{ gate = '' }) {
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -CoveringGate $gate
    $v.Pass | Should -BeFalse
    $v.Problems[0] | Should -BeLike 'the suites ran in run 123, whose gate ended*'
  }

  It 'fails when Quality is skipped, because Quality never yields' {
    Skip-Job $n @('quality')
    (Get-CiVerdict -NeedsTable $n -EventName push -CoveringGate success).Pass | Should -BeFalse
  }
}

Describe 'release-branch push (#1208)' {
  BeforeEach {
    $script:ReleaseRef = 'refs/heads/release/v0.2613.0'
    # The shape that shipped no packages: an empty fix merged into the release branch, so the push run
    # reused the tested results (queue-validated) and, finding no code, built and packed nothing.
    $script:n = Get-GreenNeed
    $n['queue-validated'] = @{ result = 'success'; outputs = @{ validated = 'true' } }
    $n['verify-rebuild'].result = 'success'
    $n['reupload-reports'].result = 'success'
    $n['changes'].outputs.code = 'false'
    Skip-Job $n (@('build', 'pack', 'quality') + $AllSuites)
  }

  It 'fails a reused run that built and packed nothing' {
    $v = Get-CiVerdict -NeedsTable $n -EventName push -Ref $ReleaseRef
    $v.Path | Should -Be 'reused'
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain 'build is skipped, but a release-branch run is what the stable publish promotes and the release PR takes coverage from'
    $v.Problems | Should -Contain 'pack is skipped, but a release-branch run is what the stable publish promotes and the release PR takes coverage from'
  }

  It 'passes a reused run that built and packed' {
    $n['changes'].outputs.code = 'true'; $n['build'].result = 'success'; $n['pack'].result = 'success'
    (Get-CiVerdict -NeedsTable $n -EventName push -Ref $ReleaseRef).Pass | Should -BeTrue
  }

  It 'fails a docs-only verdict on a release branch' {
    $n['queue-validated'] = @{ result = 'skipped'; outputs = @{} }
    $v = Get-CiVerdict -NeedsTable $n -EventName push -Ref $ReleaseRef
    $v.Path | Should -Be 'docs-only'
    $v.Pass | Should -BeFalse
  }

  It 'reports a skipped build once on the tested-here path' {
    $n['queue-validated'] = @{ result = 'skipped'; outputs = @{} }; $n['changes'].outputs.code = 'true'
    $v = Get-CiVerdict -NeedsTable $n -EventName push -Ref $ReleaseRef
    @($v.Problems | Where-Object { $_ -like 'build is *' }).Count | Should -Be 1
  }

  It 'still passes a docs-only push to <ref>' -ForEach @(@{ ref = 'refs/heads/develop' }, @{ ref = 'refs/heads/main' }, @{ ref = '' }) {
    $n['queue-validated'] = @{ result = 'skipped'; outputs = @{} }
    (Get-CiVerdict -NeedsTable $n -EventName push -Ref $ref).Pass | Should -BeTrue
  }

  It 'does not apply to a release PR, which yields its build to the push run' {
    $p = Get-GreenNeed
    $p['release-pr'] = @{ result = 'success'; outputs = @{ skip = 'true'; 'coverage-run-id' = '123' } }
    Skip-Job $p (@('format', 'build', 'pack') + $AllSuites)
    (Get-CiVerdict -NeedsTable $p -EventName pull_request -Ref 'refs/pull/1205/merge' -CoveringGate success).Pass | Should -BeTrue
  }
}

# Each native AOT host is its own path-filtered job with its own change-detector answer (#3121, #3142).
Describe 'Test · <name>: required when the change reaches it, skipped as a pass when it does not' -ForEach @(
    @{ name = 'Native AOT'; job = 'native-aot'; hostName = 'the native AOT host' },
    @{ name = 'Native AOT GraphQL'; job = 'native-aot-graphql'; hostName = 'the native AOT GraphQL host' }) {
  # A native AOT host runs only when a change touches a path its build or run reads (.github/native-aot-paths.txt, or
  # .github/native-aot-graphql-paths.txt, answered by Plan · Detect changes as native-aot or native-aot-graphql).
  # Unaffected, it is skipped and the gate reads that as a pass, so an unrelated pull request is not blocked; affected,
  # a skip has nothing proving the host ran and fails.
  It 'fails the <path> path when the change reaches <hostName> and it did not run' -ForEach @(
      @{ path = 'tested here'; event = 'pull_request'; base = 'main' },
      @{ path = 'tested here'; event = 'merge_group'; base = '' },
      @{ path = 'tested here'; event = 'push'; base = '' },
      @{ path = 'pr-fast'; event = 'pull_request'; base = 'develop' }) {
    $n = Get-GreenNeed; Skip-Job $n @($job)
    if ($event -eq 'merge_group') { Skip-Job $n @('quality'); $n['queue-quality'].result = 'success' }
    $v = Get-CiVerdict -NeedsTable $n -EventName $event -BaseRef $base -Actor someone
    $v.Path | Should -Be $path
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain "$job is skipped, but the change reaches $hostName"
  }

  It 'passes the <path> path when the change does not reach <hostName> and it was skipped' -ForEach @(
      @{ path = 'tested here'; event = 'pull_request'; base = 'main' },
      @{ path = 'pr-fast'; event = 'pull_request'; base = 'develop' }) {
    $n = Get-GreenNeed; Skip-Job $n @($job); $n['changes'].outputs[$job] = 'false'
    $v = Get-CiVerdict -NeedsTable $n -EventName $event -BaseRef $base -Actor someone
    $v.Path | Should -Be $path
    $v.Pass | Should -BeTrue
  }

  It 'requires it when the change detector gave no answer, failing toward running' {
    $n = Get-GreenNeed; Skip-Job $n @($job); $n['changes'].outputs.Remove($job)
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop).Pass | Should -BeFalse
  }

  It 'fails when it is missing from the needs while the change reaches it (renamed in the workflow only)' {
    $n = Get-GreenNeed; $n.Remove($job)
    $v = Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain "$job is missing, but the change reaches $hostName"
  }

  It 'fails on a failed run even when the change did not reach it' {
    $n = Get-GreenNeed; $n[$job].result = 'failure'; $n['changes'].outputs[$job] = 'false'
    (Get-CiVerdict -NeedsTable $n -EventName pull_request -BaseRef develop).Problems | Should -Be @("$job failure")
  }

  It 'passes a skipped run on the <path> path, where another run already covered the tree' -ForEach @(
      @{ path = 'reused' }, @{ path = 'fast-forward' }, @{ path = 'yielded' }, @{ path = 'docs-only' }) {
    $n = Get-GreenNeed; Skip-Job $n @($job)
    $event = 'push'; $gate = ''
    switch ($path) {
      'reused' {
        $n['queue-validated'] = @{ result = 'success'; outputs = @{ validated = 'true' } }
        $n['verify-rebuild'].result = 'success'; $n['reupload-reports'].result = 'success'
      }
      'fast-forward' { $n['ff-validated'] = @{ result = 'success'; outputs = @{ skip = 'true' } }; $event = 'merge_group' }
      'yielded' {
        $n['release-pr'] = @{ result = 'success'; outputs = @{ skip = 'true'; 'coverage-run-id' = '123' } }
        $event = 'pull_request'; $gate = 'success'
      }
      'docs-only' { $n['changes'].outputs = @{ code = 'false'; 'native-aot' = 'false'; 'native-aot-graphql' = 'false' } }
    }
    $v = Get-CiVerdict -NeedsTable $n -EventName $event -CoveringGate $gate
    $v.Path | Should -Be $path
    $v.Pass | Should -BeTrue
  }

  It 'is required on a release-branch push, whose change detector always answers <job>=true' {
    $n = Get-GreenNeed; Skip-Job $n @($job)
    $v = Get-CiVerdict -NeedsTable $n -EventName push -Ref 'refs/heads/release/v1.2.3'
    $v.Pass | Should -BeFalse
    $v.Problems | Should -Contain "$job is skipped, but the change reaches $hostName"
  }
}

# A queue gate whose runner never reached GitHub gets a second runner, and the gate passes only on a verdict one of the
# two reached (#3487): a pass is always a check that ran and passed, never a job that did not run one.
Describe 'a merge queue gate that got a second runner' {
  BeforeEach {
    $script:n = Get-GreenNeed
    Skip-Job $n @('quality')
    $n['queue-quality'].result = 'success'
  }

  It 'passes when every gate settled on its first runner' {
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -BeNullOrEmpty
  }

  It 'passes when <gate> reached no verdict on its first runner (<first>) and passed on the second' -ForEach @(
      foreach ($gate in @('linked-issue', 'pipeline-owner', 'pr-type', 'license-headers')) {
        foreach ($first in @('failure', 'cancelled', 'success')) { @{ gate = $gate; first = $first } }
      }) {
    $n[$gate] = @{ result = $first; outputs = @{ verdict = 'skipped' } }
    $n['queue-gates-second'] = @{ result = 'success'; outputs = @{ $gate = 'success' } }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -BeNullOrEmpty
  }

  It 'fails when <gate> failed on its first runner, whatever the job and the second runner say' -ForEach @(
      @{ gate = 'linked-issue' }, @{ gate = 'pipeline-owner' }, @{ gate = 'pr-type' }, @{ gate = 'license-headers' }) {
    # continue-on-error can make a failed job's result read success; the verdict is the check's own.
    $n[$gate] = @{ result = 'success'; outputs = @{ verdict = 'failure' } }
    $n['queue-gates-second'] = @{ result = 'success'; outputs = @{ $gate = 'success' } }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -Be @("$gate failed")
  }

  It 'fails when <gate> failed on the second runner' -ForEach @(
      @{ gate = 'linked-issue' }, @{ gate = 'pipeline-owner' }, @{ gate = 'pr-type' }, @{ gate = 'license-headers' }) {
    $n[$gate] = @{ result = 'failure'; outputs = @{} }
    $n['queue-gates-second'] = @{ result = 'failure'; outputs = @{ $gate = 'failure' } }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -Contain "$gate failed"
  }

  It 'fails when <gate> reached no verdict on either runner (second: <second>)' -ForEach @(
      foreach ($gate in @('linked-issue', 'pipeline-owner', 'pr-type', 'license-headers')) {
        foreach ($second in @('skipped', 'success')) { @{ gate = $gate; second = $second } }
      }) {
    $n[$gate] = @{ result = 'success'; outputs = @{} }
    $n['queue-gates-second'] = @{ result = $second; outputs = @{ $gate = '' } }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -Be @("$gate reached no verdict on either of its runners")
  }

  It 'fails when <gate> was skipped or is missing from the needs' -ForEach @(
      @{ gate = 'linked-issue' }, @{ gate = 'pipeline-owner' }, @{ gate = 'pr-type' }, @{ gate = 'license-headers' }) {
    $n[$gate] = @{ result = 'skipped'; outputs = @{} }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Pass | Should -BeFalse
    $n.Remove($gate)
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Pass | Should -BeFalse
  }

  It 'passes when the group was listed by the second runner' {
    $n['queue-prs'] = @{ result = 'failure'; outputs = @{} }
    $n['queue-prs-second'] = @{ result = 'success'; outputs = @{ numbers = '11' } }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -BeNullOrEmpty
  }

  It 'fails when neither runner could list the group''s pull requests' {
    $n['queue-prs'] = @{ result = 'success'; outputs = @{} }
    (Get-CiVerdict -NeedsTable $n -EventName merge_group).Problems | Should -Be @('queue-prs named no pull request on either of its runners')
  }

  It 'fails a fast-forward run with a failed gate too' {
    $n['ff-validated'] = @{ result = 'success'; outputs = @{ skip = 'true' } }
    $n['pipeline-owner'].outputs.verdict = 'failure'
    $v = Get-CiVerdict -NeedsTable $n -EventName merge_group
    $v.Path | Should -Be 'fast-forward'
    $v.Problems | Should -Be @('pipeline-owner failed')
  }

  It 'judges <gate> by its job''s result on a pull request, which has no second runner' -ForEach @(
      @{ gate = 'linked-issue' }, @{ gate = 'pipeline-owner' }, @{ gate = 'pr-type' }, @{ gate = 'license-headers' }) {
    $p = Get-GreenNeed
    $p[$gate] = @{ result = 'failure'; outputs = @{} }
    (Get-CiVerdict -NeedsTable $p -EventName pull_request -BaseRef develop).Problems | Should -Be @("$gate failure")
  }
}

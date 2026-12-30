# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Which jobs of ci.yml run in the merge queue, read from the workflow itself (#2602).
#
# Plan · Detect changes answers one question for every job that builds or tests: does this change touch code? It used
# to skip its filter on a merge_group event, leaving `code` empty there, and every consumer had to remember to add
# `|| github.event_name == 'merge_group'` to its own condition. Build · Compile net10.0 did not, so it never ran in the
# merge queue at all, although its comment says it does: a combination of pull requests that breaks only the net10.0
# build was first seen on a release branch. Now the filter answers on every event (a queue run has no base to compare,
# so it answers code), and the jobs read the one answer.
#
# A fast-forward queue run (Plan · Reuse the PR's results) reuses the pull request run's verdict for the same tree, so
# every job gated on that answer also stands down on a fast-forward, as Compile, Analyzers and Quality do. Pack packs
# this run's build, so it runs only after that build succeeded: on a fast-forward Compile is skipped and Pack with it.
#
# Owner: the comments on the changes, ff-validated, compile-net10 and pack jobs in .github/workflows/ci.yml.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:CiLines = Get-Content -LiteralPath (Join-Path $Root '.github' 'workflows' 'ci.yml')

  # The lines of one job: from its key at two spaces under `jobs:` to the next job's key.
  function script:Get-JobLines([string[]]$Lines, [string]$Job) {
    $start = [array]::IndexOf($Lines, "  ${Job}:")
    if ($start -lt 0) { throw "ci.yml has no job '$Job'." }
    $end = $start + 1
    while ($end -lt $Lines.Count -and $Lines[$end] -notmatch '^  [A-Za-z0-9_-]+:\s*$' -and $Lines[$end] -notmatch '^\S') { $end++ }
    return $Lines[$start..($end - 1)]
  }

  # A job's needs (flow list) and its if (inline or a folded block), joined into one line.
  function script:Get-JobGate([string[]]$JobLines) {
    $needs = @()
    $condition = ''
    for ($i = 0; $i -lt $JobLines.Count; $i++) {
      if ($JobLines[$i] -match '^    needs:\s*\[(.*)\]') {
        $needs = @($Matches[1] -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
      }
      if ($JobLines[$i] -match '^    if:\s*(.*)$') {
        $condition = $Matches[1]
        if ($condition -match '^[>|][-+]?\s*$') {
          $block = @()
          while ($i + 1 -lt $JobLines.Count -and $JobLines[$i + 1] -match '^      ') { $block += $JobLines[$i + 1].Trim(); $i++ }
          $condition = $block -join ' '
        }
      }
    }
    return [pscustomobject]@{ Needs = $needs; If = $condition }
  }

  # Every job of ci.yml, by name.
  function script:Get-CiJobs {
    $jobs = [ordered]@{}
    foreach ($line in $CiLines) {
      if ($line -match '^  ([A-Za-z0-9_-]+):\s*$') { $jobs[$Matches[1]] = Get-JobGate (Get-JobLines $CiLines $Matches[1]) }
    }
    return $jobs
  }

  # The Detect changed paths step of the changes job: its own if, and its script.
  function script:Get-ChangeFilterStep {
    $lines = Get-JobLines $CiLines 'changes'
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^      - name: Detect changed paths') { $start = $i; break } }
    if ($start -lt 0) { throw 'The changes job has no "Detect changed paths" step.' }
    $condition = ''
    $script = @()
    for ($i = $start + 1; $i -lt $lines.Count -and $lines[$i] -notmatch '^      - '; $i++) {
      if ($lines[$i] -match '^        if:\s*(.*)$') { $condition = $Matches[1] }
      if ($lines[$i] -match '^        run: \|') {
        while ($i + 1 -lt $lines.Count -and ($lines[$i + 1] -match '^          ' -or $lines[$i + 1] -match '^\s*$')) {
          $script += ($lines[$i + 1] -replace '^          ', ''); $i++
        }
      }
    }
    return [pscustomobject]@{ If = $condition; Script = ($script -join "`n") }
  }
}

Describe 'Plan · Detect changes answers on every event (#2602)' {
  It 'runs its filter in the merge queue too' {
    (Get-ChangeFilterStep).If | Should -Not -Match 'merge_group' -Because 'a skipped filter leaves code empty, and a job that reads it alone then never runs in the queue'
  }

  It 'answers code for a merge_group event, which has no base to compare against' {
    $step = Get-ChangeFilterStep
    $step.Script | Should -Not -BeNullOrEmpty
    $scriptFile = Join-Path $TestDrive 'filter.sh'
    $outputFile = Join-Path $TestDrive 'output.txt'
    Set-Content -LiteralPath $scriptFile -Value $step.Script
    New-Item -ItemType File -Path $outputFile -Force | Out-Null
    $env:EVENT = 'merge_group'; $env:PR_BASE = ''; $env:PR_HEAD = ''; $env:BEFORE = ''
    $env:GITHUB_OUTPUT = $outputFile; $env:GITHUB_REF = 'refs/heads/gh-readonly-queue/develop/pr-1-abc'
    try {
      bash $scriptFile | Out-Null
      $LASTEXITCODE | Should -Be 0
    } finally {
      Remove-Item Env:EVENT, Env:PR_BASE, Env:PR_HEAD, Env:BEFORE, Env:GITHUB_OUTPUT, Env:GITHUB_REF -ErrorAction SilentlyContinue
    }
    Get-Content -LiteralPath $outputFile | Should -Be @('code=true', 'native-aot=true', 'native-aot-graphql=true')
  }

  It 'publishes the <answer> answer as a job output' -ForEach @(@{ answer = 'native-aot' }, @{ answer = 'native-aot-graphql' }) {
    (Get-JobLines $CiLines 'changes') -join "`n" | Should -Match "(?m)^      ${answer}: \$\{\{ steps\.filter\.outputs\.${answer} \}\}"
  }
}

# The native AOT hosts (#3121, #3142) are required suites of ci.yml, path-filtered: each runs when the change reaches a
# path its build or run reads and is otherwise skipped, which the gate counts as a pass (Test-CiResult.ps1). The filter
# step is run here as a script, the way the GitHub runner runs it, with the path scripts stood in for: the path-list
# script answers per list, so each host's answer is shown to come from its own list.
Describe 'Plan · Detect changes answers native-aot and native-aot-graphql (#3121, #3142)' {
  BeforeAll {
    $script:Step = (Get-ChangeFilterStep).Script
    function script:Invoke-Filter([string]$Event, [string]$Ref = 'refs/heads/feature', [int]$InertExit = 1, [int]$NativeAotExit = 0, [int]$GraphQLExit = 0) {
      $dir = Join-Path $TestDrive ([guid]::NewGuid())
      New-Item -ItemType Directory -Path (Join-Path $dir '.github' 'scripts') -Force | Out-Null
      Set-Content -LiteralPath (Join-Path $dir '.github' 'scripts' 'Test-InertDiff.ps1') -Value "exit $InertExit"
      Set-Content -LiteralPath (Join-Path $dir '.github' 'scripts' 'Test-DiffTouchesPathList.ps1') -Value @(
        'param([string]$Base, [string]$Head, [string]$List)'
        "switch (`$List) { '.github/native-aot-paths.txt' { exit $NativeAotExit } '.github/native-aot-graphql-paths.txt' { exit $GraphQLExit } default { exit 9 } }")
      $scriptFile = Join-Path $dir 'filter.sh'
      $outputFile = Join-Path $dir 'output.txt'
      Set-Content -LiteralPath $scriptFile -Value $Step
      New-Item -ItemType File -Path $outputFile -Force | Out-Null
      $env:EVENT = $Event; $env:PR_BASE = 'base'; $env:PR_HEAD = 'head'; $env:BEFORE = 'before'
      $env:GITHUB_OUTPUT = $outputFile; $env:GITHUB_REF = $Ref; $env:GITHUB_SHA = 'sha'
      Push-Location $dir
      try {
        bash $scriptFile | Out-Null
        $LASTEXITCODE | Should -Be 0
      } finally {
        Pop-Location
        Remove-Item Env:EVENT, Env:PR_BASE, Env:PR_HEAD, Env:BEFORE, Env:GITHUB_OUTPUT, Env:GITHUB_REF, Env:GITHUB_SHA -ErrorAction SilentlyContinue
      }
      return @(Get-Content -LiteralPath $outputFile)
    }
  }

  It 'answers native-aot=true when the change touches the native AOT paths' {
    Invoke-Filter -Event pull_request -NativeAotExit 0 -GraphQLExit 1 | Should -Be @('code=true', 'native-aot=true', 'native-aot-graphql=false')
  }

  It 'answers native-aot-graphql=true when the change touches the native AOT GraphQL paths' {
    Invoke-Filter -Event pull_request -NativeAotExit 1 -GraphQLExit 0 | Should -Be @('code=true', 'native-aot=false', 'native-aot-graphql=true')
  }

  It 'answers both false when the change is code that reaches neither host' {
    Invoke-Filter -Event pull_request -NativeAotExit 1 -GraphQLExit 1 | Should -Be @('code=true', 'native-aot=false', 'native-aot-graphql=false')
  }

  It 'answers both false for a docs-only change' {
    Invoke-Filter -Event push -InertExit 0 | Should -Be @('code=false', 'native-aot=false', 'native-aot-graphql=false')
  }

  It 'answers both true on a release-branch push, whatever changed' {
    Invoke-Filter -Event push -Ref 'refs/heads/release/v1.2.3' -NativeAotExit 1 -GraphQLExit 1 |
      Should -Be @('code=true', 'native-aot=true', 'native-aot-graphql=true')
  }
}

Describe 'Build · No-op rebuild is a check the gate counts (#3302)' {
  BeforeAll {
    $script:Jobs = Get-CiJobs
  }

  # A failing no-op rebuild once merged: the gate is the one required check on develop, and the job was not in its
  # needs, so its failure reached nothing that blocks.
  It 'is in the needs of the gate, so its failure fails the gate' {
    $Jobs['ci-result'].Needs | Should -Contain 'noop-rebuild'
  }
}

Describe 'Test · Native AOT is a ci.yml suite the gate counts (#3121)' {
  BeforeAll {
    $script:Jobs = Get-CiJobs
    $script:JobText = (Get-JobLines $CiLines 'native-aot') -join "`n"
  }

  It 'runs only when the change detector says the change reaches it' {
    $Jobs['native-aot'].Needs | Should -Contain 'changes'
    $Jobs['native-aot'].If | Should -Match "needs\.changes\.outputs\.native-aot == 'true'"
  }

  It 'stands down where another run already covered the tree: <job>' -ForEach @(
      @{ job = 'queue-validated'; condition = "needs\.queue-validated\.outputs\.validated != 'true'" },
      @{ job = 'ff-validated'; condition = "needs\.ff-validated\.outputs\.skip != 'true'" },
      @{ job = 'release-pr'; condition = "needs\.release-pr\.outputs\.skip != 'true'" }) {
    $Jobs['native-aot'].Needs | Should -Contain $job
    $Jobs['native-aot'].If | Should -Match $condition
  }

  It 'is in the needs of <consumer>' -ForEach @(
      @{ consumer = 'ci-result' }, @{ consumer = 'prerelease-publish' }, @{ consumer = 'release-publish' }, @{ consumer = 'notify-cancelled' }) {  # review-checks:allow: notify-cancelled is the ci.yml job id
    $Jobs[$consumer].Needs | Should -Contain 'native-aot'
  }

  It 'must have passed for a hotfix to publish from a release branch, where it always runs' {
    $Jobs['release-publish'].If | Should -Match "needs\.native-aot\.result == 'success'"
  }

  It 'keeps <what>' -ForEach @(
      @{ what = 'the name the gate and the branch rules read'; pattern = 'name: Test · Native AOT' },
      @{ what = 'the native toolchain install'; pattern = 'apt-get install --yes --no-install-recommends clang zlib1g-dev' },
      @{ what = 'PostgreSQL from the CI image mirror'; pattern = 'uses: \./\.github/actions/use-ci-image-mirror' },
      @{ what = 'the mirror prefix on the PostgreSQL image'; pattern = 'TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX' },
      @{ what = 'the floor on collected tests'; pattern = '--minimum-expected-tests \d+' },
      @{ what = 'the TRX upload'; pattern = 'name: trx-native-aot-' },
      @{ what = 'the image drift guard'; pattern = 'Test-CiImagePulls\.ps1' }) {
    $JobText | Should -Match $pattern
  }

  # The mirror action sets the prefix with a trailing slash, the Testcontainers convention; joining it with another
  # slash gave "ci-mirror//pgvector/..." and docker refused the reference (first PR run of #3145).
  It 'joins the mirror prefix to the PostgreSQL image into a valid reference, with prefix "<prefix>"' -ForEach @(
      @{ prefix = 'ghcr.io/whizbang-lib/ci-mirror/'; expected = 'ghcr.io/whizbang-lib/ci-mirror/pgvector/pgvector:pg17' },
      @{ prefix = 'ghcr.io/whizbang-lib/ci-mirror'; expected = 'ghcr.io/whizbang-lib/ci-mirror/pgvector/pgvector:pg17' },
      @{ prefix = ''; expected = 'pgvector/pgvector:pg17' }) {
    $lines = @($JobText -split "`n" | Where-Object { $_ -match '^\s*(image="\$POSTGRES_IMAGE"|if \[ -n "\$\{TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX)' } |
        ForEach-Object { $_.Trim() })
    $lines.Count | Should -Be 2 -Because 'the step builds the image reference in exactly these two lines'
    $script = ($lines + 'printf %s "$image"') -join "`n"
    $env:POSTGRES_IMAGE = 'pgvector/pgvector:pg17'
    $env:TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX = $prefix
    try {
      $actual = bash -c $script
    } finally {
      Remove-Item Env:POSTGRES_IMAGE, Env:TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX -ErrorAction SilentlyContinue
    }
    $actual | Should -Be $expected
  }

  It 'is the only workflow that runs the native AOT host, so no pull request runs it twice' {
    $runners = @(Get-ChildItem (Join-Path $Root '.github' 'workflows') -Filter '*.yml' |
        Where-Object { (Get-Content -Raw $_.FullName) -match 'dotnet publish tests/Whizbang\.NativeAot\.Integration\.Tests' } |
        ForEach-Object Name)
    $runners | Should -Be @('ci.yml')
  }
}

# The native AOT GraphQL host (#3142): tests/Whizbang.NativeAot.GraphQL.Tests, published with native AOT and run as a
# native executable, with its publish's trim and AOT warnings held to a baseline. Path-filtered like the other host, from
# its own list and its own change-detector answer.
Describe 'Test · Native AOT GraphQL is a ci.yml suite the gate counts (#3142)' {
  BeforeAll {
    $script:Jobs = Get-CiJobs
    $script:JobText = (Get-JobLines $CiLines 'native-aot-graphql') -join "`n"
  }

  It 'runs only when the change detector says the change reaches it' {
    $Jobs['native-aot-graphql'].Needs | Should -Contain 'changes'
    $Jobs['native-aot-graphql'].If | Should -Match "needs\.changes\.outputs\.native-aot-graphql == 'true'"
  }

  It 'answers from its own path list' {
    (Get-ChangeFilterStep).Script | Should -Match 'Test-DiffTouchesPathList\.ps1 -Base "\$BASE" -Head "\$HEAD" -List \.github/native-aot-graphql-paths\.txt'
  }

  It 'stands down where another run already covered the tree: <job>' -ForEach @(
      @{ job = 'queue-validated'; condition = "needs\.queue-validated\.outputs\.validated != 'true'" },
      @{ job = 'ff-validated'; condition = "needs\.ff-validated\.outputs\.skip != 'true'" },
      @{ job = 'release-pr'; condition = "needs\.release-pr\.outputs\.skip != 'true'" }) {
    $Jobs['native-aot-graphql'].Needs | Should -Contain $job
    $Jobs['native-aot-graphql'].If | Should -Match $condition
  }

  It 'is in the needs of <consumer>' -ForEach @(
      @{ consumer = 'ci-result' }, @{ consumer = 'prerelease-publish' }, @{ consumer = 'release-publish' }, @{ consumer = 'notify-cancelled' }) {  # review-checks:allow: notify-cancelled is the ci.yml job id
    $Jobs[$consumer].Needs | Should -Contain 'native-aot-graphql'
  }

  It 'must have passed for a hotfix to publish from a release branch, where it always runs' {
    $Jobs['release-publish'].If | Should -Match "needs\.native-aot-graphql\.result == 'success'"
  }

  It 'keeps <what>' -ForEach @(
      @{ what = 'the name the gate and the branch rules read'; pattern = 'name: Test · Native AOT GraphQL' },
      @{ what = 'the native toolchain install'; pattern = 'apt-get install --yes --no-install-recommends clang zlib1g-dev' },
      @{ what = 'the publish log the baseline check reads'; pattern = '-fileLoggerParameters:"Verbosity=minimal;LogFile=\$PUBLISH_LOG"' },
      @{ what = 'the warning baseline check on that log'; pattern = 'Test-NativeAotWarningBaseline\.ps1 -Log "\$env:PUBLISH_LOG" -Baseline tests/Whizbang\.NativeAot\.GraphQL\.Tests/native-aot-warnings\.txt' },
      @{ what = 'the floor on collected tests'; pattern = '--minimum-expected-tests \d+' },
      @{ what = 'the TRX upload'; pattern = 'name: trx-native-aot-graphql-' }) {
    $JobText | Should -Match $pattern
  }

  # The floor is the number of tests the host ships, so a run that lost one (a class the generator stopped finding, a
  # test file left out of the build) fails instead of passing on fewer.
  It 'sets the floor to the number of tests the host ships' {
    $floor = [int]([regex]::Match($JobText, '--minimum-expected-tests (\d+)').Groups[1].Value)
    $sources = Get-ChildItem -LiteralPath (Join-Path $Root 'tests' 'Whizbang.NativeAot.GraphQL.Tests') -Filter '*.cs' -File
    $tests = @($sources | ForEach-Object { Select-String -LiteralPath $_.FullName -Pattern '^\s*\[Test\]\s*$' }).Count
    $tests | Should -BeGreaterThan 0
    $floor | Should -Be $tests
  }

  It 'is the only workflow that runs the native AOT GraphQL host, so no pull request runs it twice' {
    $runners = @(Get-ChildItem (Join-Path $Root '.github' 'workflows') -Filter '*.yml' |
        Where-Object { (Get-Content -Raw $_.FullName) -match 'dotnet publish tests/Whizbang\.NativeAot\.GraphQL\.Tests' } |
        ForEach-Object Name)
    $runners | Should -Be @('ci.yml')
  }
}

Describe 'Every job gated on the change filter honors a fast-forward (#2602)' {
  BeforeAll {
    $script:Jobs = Get-CiJobs
    $script:CodeGated = @($Jobs.Keys | Where-Object { $Jobs[$_].If -match 'needs\.changes\.outputs\.(code|native-aot|native-aot-graphql)\b' })
  }

  It 'finds the code-gated jobs, so the rule below is not vacuous' {
    $CodeGated | Should -Contain 'build'
    $CodeGated | Should -Contain 'analyzers'
    $CodeGated | Should -Contain 'compile-net10'
    $CodeGated | Should -Contain 'native-aot'
    $CodeGated | Should -Contain 'native-aot-graphql'
  }

  It 'stands each one down when the queue reuses the pull request run for the same tree' {
    $missing = foreach ($job in $CodeGated) {
      if ($Jobs[$job].Needs -notcontains 'ff-validated' -or $Jobs[$job].If -notmatch "needs\.ff-validated\.outputs\.skip != 'true'") { $job }
    }
    $missing | Should -BeNullOrEmpty -Because 'the pull request run already did this work for the tree a fast-forward merges; add ff-validated to its needs and its if'
  }
}

Describe 'Build · Pack packs only a build this run made (#2602)' {
  It 'runs only after Compile succeeded, so a fast-forward that skips Compile skips Pack' {
    $pack = (Get-CiJobs)['pack']
    $pack.Needs | Should -Contain 'build'
    $pack.If | Should -Match "needs\.build\.result == 'success'"
  }

  It 'reads the same skip as Compile, so the two cannot drift apart' {
    $build = (Get-CiJobs)['build']
    $build.If | Should -Match "needs\.ff-validated\.outputs\.skip != 'true'"
  }
}

# A pwsh step reads an environment variable as $env:NAME. Written bash-style, "$NAME" is an unset PowerShell variable,
# so the step gets an empty string: the native GraphQL job's warning-baseline check failed that way, binding an empty
# -Log (#3142).
Describe 'ci.yml · pwsh steps read environment variables as $env:NAME (#3142)' {
  It 'has no pwsh step that reads an environment variable bash-style' {
    $offenders = [System.Collections.Generic.List[string]]::new()
    $steps = [System.Collections.Generic.List[object]]::new()
    $current = $null
    foreach ($line in $script:CiLines) {
      if ($line -match '^\s{6}- ') {
        if ($null -ne $current) { $steps.Add($current) }
        $current = [System.Collections.Generic.List[string]]::new()
      } elseif ($line -match '^  [A-Za-z0-9_-]+:\s*$') {
        if ($null -ne $current) { $steps.Add($current) }
        $current = $null
      }
      if ($null -ne $current) { $current.Add($line) }
    }
    if ($null -ne $current) { $steps.Add($current) }

    # The names the workflow sets as environment variables (the keys of its env blocks), so PowerShell's own
    # variables ($LASTEXITCODE and the like) are not mistaken for them.
    $envNames = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($line in $script:CiLines) {
      if ($line -match '^\s+([A-Z][A-Z0-9_]+):') { [void]$envNames.Add($Matches[1]) }
    }

    foreach ($step in $steps) {
      if (-not ($step | Where-Object { $_ -match '^\s+shell:\s*pwsh\s*$' })) { continue }
      $text = ($step -join "`n") -replace '\$\{\{[^}]*\}\}', '' -replace '\$env:[A-Za-z_][A-Za-z0-9_]*', ''
      foreach ($match in [regex]::Matches($text, '\$([A-Z][A-Z0-9_]{2,})\b')) {
        if ($envNames.Contains($match.Groups[1].Value)) {
          $offenders.Add("$($step[0].Trim()): `$$($match.Groups[1].Value)")
        }
      }
    }

    $offenders | Should -BeNullOrEmpty -Because 'PowerShell reads an environment variable as $env:NAME'
  }
}

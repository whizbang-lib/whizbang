# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A read of a step output nothing wrote is an empty string in GitHub Actions: no error, no warning. The
# release dry run built its version from four GitVersion outputs its step never wrote (#2648), and the
# reusable version workflow published major, minor and patch outputs that were always empty. These tests
# hold every workflow and composite action to "every steps.<id>.outputs.<name> read has a writer".

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:ScriptPath = Join-Path $PSScriptRoot '..' 'Find-UnwrittenStepOutputs.ps1'
  . $ScriptPath

  # A throwaway repository with one workflow (and, when given, actions and scripts).
  function New-FixtureRepository {
    param([string[]]$Workflow, [hashtable]$Actions = @{}, [hashtable]$Scripts = @{})
    $dir = Join-Path ([System.IO.Path]::GetTempPath()) "unwritten-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path (Join-Path $dir '.github' 'workflows') -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $dir '.github' 'scripts') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $dir '.github' 'workflows' 'w.yml') -Value $Workflow
    foreach ($name in $Actions.Keys) {
      New-Item -ItemType Directory -Path (Join-Path $dir '.github' 'actions' $name) -Force | Out-Null
      Set-Content -LiteralPath (Join-Path $dir '.github' 'actions' $name 'action.yml') -Value $Actions[$name]
    }
    foreach ($name in $Scripts.Keys) { Set-Content -LiteralPath (Join-Path $dir '.github' 'scripts' $name) -Value $Scripts[$name] }
    $dir
  }

  # A one-job workflow whose steps are the given lines.
  function New-Workflow([string[]]$StepLines) {
    @('on: push', 'jobs:', '  only:', '    runs-on: ubuntu-latest', '    steps:') + $StepLines
  }
}

Describe 'Get-RunOutputName' {
  It 'reads an echo into GITHUB_OUTPUT, quoted or not' {
    $names = Get-RunOutputName -Lines @('echo "semVer=$SEMVER" >> "$GITHUB_OUTPUT"', 'echo "major=$MAJOR" >> $GITHUB_OUTPUT')
    $names | Sort-Object | Should -Be @('major', 'semVer')
  }

  It 'reads a one-line { ...; } group and a group that spans lines' {
    $names = Get-RunOutputName -Lines @(
      '{ echo "version=$V"; echo "run-id=$R"; } >> "$GITHUB_OUTPUT"',
      'if true; then',
      '  {',
      '    echo "first=1"',
      '    printf ''second=%s\n'' "$X"',
      '  } >> "$GITHUB_OUTPUT"',
      'fi')
    $names | Sort-Object | Should -Be @('first', 'run-id', 'second', 'version')
  }

  It 'stops a multi-line group at its opening brace' {
    $names = Get-RunOutputName -Lines @('echo "outside=1"', 'run() {', '  echo "inside=1"', '} >> "$GITHUB_OUTPUT"')
    $names | Should -Be @('inside')
  }

  It 'reads a delimited value and the names of a cat heredoc' {
    (Get-RunOutputName -Lines @('echo "message<<EOF" >> "$GITHUB_OUTPUT"')) | Should -Be @('message')
    $names = Get-RunOutputName -Lines @('cat <<EOF >> "$GITHUB_OUTPUT"', 'alpha=1', 'beta=$B', 'EOF', 'gamma=3')
    $names | Sort-Object | Should -Be @('alpha', 'beta')
  }

  It 'reads the names a one-line helper is called with' {
    $names = Get-RunOutputName -Lines @(
      'out() { echo "$1=$2" >> "$GITHUB_OUTPUT"; }',
      'out code true',
      'if [ -n "$X" ]; then out "url" "$X"; fi',
      'echo done; out pr-number 5')
    $names | Sort-Object | Should -Be @('code', 'pr-number', 'url')
  }

  It 'reads PowerShell strings piped to the output file' {
    $names = Get-RunOutputName -Lines @(
      '"count=$count" | Out-File -FilePath $env:GITHUB_OUTPUT -Append',
      '"coverage-framework=$coverage" >> $env:GITHUB_OUTPUT')
    $names | Sort-Object | Should -Be @('count', 'coverage-framework')
  }

  It 'reads core.setOutput in a github-script step' {
    (Get-RunOutputName -Lines @("core.setOutput('pr', number);", 'core.setOutput("head", sha)')) | Sort-Object | Should -Be @('head', 'pr')
  }

  It 'ignores variables, assignments that never reach the output file, and GITHUB_OUTPUT itself' {
    $names = Get-RunOutputName -Lines @(
      'SEMVER=$(jq -r .SemVer f.json)',
      'echo "skip=$1" >> "$GITHUB_OUTPUT"',
      'echo "$name=$value" >> "$GITHUB_OUTPUT"',
      'GITHUB_OUTPUT="$RUNNER_TEMP/x.txt" \')
    $names | Should -Be @('skip')
  }

  It 'returns an empty list for no lines' {
    @(Get-RunOutputName -Lines @()).Count | Should -Be 0
  }
}

Describe 'Get-WorkflowJob' {
  It 'splits a workflow at its jobs and stops at the next top-level key' {
    $dir = New-FixtureRepository -Workflow @('on: push', 'jobs:', '  one:', '    a: 1', '  two:', '    b: 2', 'env:', '  c: 3')
    $jobs = @(Get-WorkflowJob -Path (Join-Path $dir '.github' 'workflows' 'w.yml'))
    $jobs.Name | Should -Be @('one', 'two')
    $jobs[1].Lines | Should -Be @('    b: 2')
    $jobs[0].File | Should -Be 'w.yml'
  }

  It 'returns nothing for a workflow with no jobs' {
    $dir = New-FixtureRepository -Workflow @('on: push')
    @(Get-WorkflowJob -Path (Join-Path $dir '.github' 'workflows' 'w.yml')).Count | Should -Be 0
  }

  It 'treats a composite action''s runs: block as one job, and an action without one as none' {
    $dir = New-FixtureRepository -Workflow @('on: push') -Actions @{
      composite = @('name: c', 'runs:', '  using: composite', '  steps:', '    - run: echo hi', 'branding:', '  icon: x')
      docker    = @('name: d', 'inputs: {}')
    }
    $job = Get-WorkflowJob -Path (Join-Path $dir '.github' 'actions' 'composite' 'action.yml') -DisplayName 'actions/composite'
    $job.Name | Should -Be 'runs'
    $job.File | Should -Be 'actions/composite'
    $job.Lines | Should -Be @('  using: composite', '  steps:', '    - run: echo hi')
    @(Get-WorkflowJob -Path (Join-Path $dir '.github' 'actions' 'docker' 'action.yml')).Count | Should -Be 0
  }
}

Describe 'Get-JobStep' {
  It 'reads each step''s id and uses, on the dash line or as its own key' {
    $steps = @(Get-JobStep -Lines @(
        '    runs-on: x', '    steps:',
        '      - id: first', '        run: echo 1',
        '',
        '      - name: second', '        id: second  # why', '        uses: actions/x@abc # v1', '        with:', '          id: not-a-step-id',
        '      - uses: ./.github/actions/y',
        '    outputs:', '      z: 1'))
    $steps.Count | Should -Be 3
    $steps[0].Id | Should -Be 'first'
    $steps[1].Id | Should -Be 'second'
    $steps[1].Uses | Should -Be 'actions/x@abc'
    $steps[2].Id | Should -BeNullOrEmpty
    $steps[2].Uses | Should -Be './.github/actions/y'
    $steps[0].Lines | Should -Contain ''
  }

  It 'returns nothing for a job without steps' {
    @(Get-JobStep -Lines @('    uses: ./.github/workflows/x.yml')).Count | Should -Be 0
  }
}

Describe 'Get-ScriptDeclaredOutput and Get-ActionDeclaredOutput' {
  It 'reads a script''s Step outputs line' {
    $dir = New-FixtureRepository -Workflow @('on: push') -Scripts @{ 'S.ps1' = @('# Step outputs: run-id, artifact-name,', 'x') }
    Get-ScriptDeclaredOutput -Path (Join-Path $dir '.github' 'scripts' 'S.ps1') | Should -Be @('run-id', 'artifact-name')
  }

  It 'reads the keys under an action''s outputs: block and nothing after it' {
    $dir = New-FixtureRepository -Workflow @('on: push') -Actions @{ a = @('name: a', 'outputs:', '  one:', '    value: 1', '  two:', '    value: 2', 'runs:', '  using: composite') }
    Get-ActionDeclaredOutput -Path (Join-Path $dir '.github' 'actions' 'a' 'action.yml') | Should -Be @('one', 'two')
  }
}

Describe 'Find-UnwrittenStepOutput' {
  It 'reports a read whose step does not write the name, and one whose step does not exist' {
    $dir = New-FixtureRepository -Workflow (New-Workflow @(
        '      - id: gv', '        run: echo "semVer=1" >> "$GITHUB_OUTPUT"',
        '      - run: echo "${{ steps.gv.outputs.semVer }} ${{ steps.gv.outputs.major }} ${{ steps.nope.outputs.x }} ${{ steps.gv.outputs.major }}"'))
    $found = @(Find-RepositoryUnwrittenStepOutput -Root $dir)
    $found.Count | Should -Be 2
    $found[0].Output | Should -Be 'major'
    $found[0].Reason | Should -Be 'the step writes: semVer'
    $found[0].File | Should -Be 'workflows/w.yml'
    $found[0].Job | Should -Be 'only'
    $found[1].Step | Should -Be 'nope'
    $found[1].Reason | Should -Be 'no step has this id'
  }

  It 'matches names without regard to case, as GitHub does' {
    $dir = New-FixtureRepository -Workflow (New-Workflow @(
        '      - id: gv', '        run: echo "semVer=1" >> "$GITHUB_OUTPUT"', '      - run: echo "${{ steps.gv.outputs.SEMVER }}"'))
    @(Find-RepositoryUnwrittenStepOutput -Root $dir).Count | Should -Be 0
  }

  It 'takes a local action''s declared outputs and a third-party action''s listed ones' {
    $dir = New-FixtureRepository -Workflow (New-Workflow @(
        '      - id: local', '        uses: ./.github/actions/a',
        '      - id: token', '        uses: Vendor/Token@0123 # v1',
        '      - run: echo "${{ steps.local.outputs.one }} ${{ steps.token.outputs.token }} ${{ steps.token.outputs.other }}"')) `
      -Actions @{ a = @('name: a', 'outputs:', '  one:', '    value: 1', 'runs:', '  using: composite', '  steps: []') }
    $found = @(Find-RepositoryUnwrittenStepOutput -Root $dir -ActionOutputs @{ 'vendor/token' = @('token') })
    $found.Output | Should -Be @('other')
  }

  It 'gives an unlisted third-party action no outputs' {
    $dir = New-FixtureRepository -Workflow (New-Workflow @('      - id: t', '        uses: vendor/token@0123', '      - run: echo "${{ steps.t.outputs.token }}"'))
    (@(Find-RepositoryUnwrittenStepOutput -Root $dir -ActionOutputs @{})).Output | Should -Be @('token')
  }

  It 'takes the outputs a repository script declares, and an inline declaration' {
    $dir = New-FixtureRepository -Workflow (New-Workflow @(
        '      - id: s', '        run: pwsh .github/scripts/S.ps1',
        '      - id: missing', '        run: ./.github/scripts/Missing.ps1',
        '      - id: inline', '        shell: pwsh', '        run: |', '          # Step outputs: dyn-a, dyn-b',
        '          foreach ($n in ''dyn-a'', ''dyn-b'') { "$n=1" >> $env:GITHUB_OUTPUT }',
        '      - run: echo "${{ steps.s.outputs.run-id }} ${{ steps.inline.outputs.dyn-b }} ${{ steps.missing.outputs.x }}"')) `
      -Scripts @{ 'S.ps1' = @('# Step outputs: run-id', '"run-id=1" | Add-Content $env:GITHUB_OUTPUT') }
    (@(Find-RepositoryUnwrittenStepOutput -Root $dir)).Output | Should -Be @('x')
  }

  It 'checks composite actions as well as workflows' {
    $dir = New-FixtureRepository -Workflow @('on: push') -Actions @{
      c = @('name: c', 'runs:', '  using: composite', '  steps:', '    - id: a', '      shell: bash', '      run: echo "x=1" >> "$GITHUB_OUTPUT"', '    - shell: bash', '      run: echo "${{ steps.a.outputs.y }}"')
    }
    $found = @(Find-RepositoryUnwrittenStepOutput -Root $dir)
    $found.File | Should -Be @('actions/c')
    $found.Output | Should -Be @('y')
  }

  It 'exits 1 and lists the findings when run as a script, and 0 when there are none' {
    $bad = New-FixtureRepository -Workflow (New-Workflow @('      - id: a', '        run: "true"', '      - run: echo "${{ steps.a.outputs.y }}"'))
    $out = & pwsh -NoProfile -File $ScriptPath -Root $bad
    $LASTEXITCODE | Should -Be 1
    ($out -join "`n") | Should -Match 'no step has this id|the step writes'
    $good = New-FixtureRepository -Workflow (New-Workflow @('      - run: "true"'))
    & pwsh -NoProfile -File $ScriptPath -Root $good | Out-Null
    $LASTEXITCODE | Should -Be 0
  }
}

Describe 'Step output declarations' {
  BeforeAll {
    # Every '# Step outputs:' line in the repository: in a script, or inside a workflow step.
    $script:Declarations = @(
      foreach ($file in @(Get-ChildItem (Join-Path $Root '.github' 'scripts') -Filter '*.ps1') + @(Get-ChildItem (Join-Path $Root '.github' 'workflows') -Filter '*.yml')) {
        $text = Get-Content -Raw -LiteralPath $file.FullName
        foreach ($m in [regex]::Matches($text, '(?m)^\s*#\s*Step outputs:\s*(.+)$')) {
          foreach ($name in ($m.Groups[1].Value -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
            [pscustomobject]@{ File = $file.Name; Name = $name; Rest = $text.Remove($m.Index, $m.Length) }
          }
        }
      })
  }

  It 'is on every repository script that writes step outputs' {
    $undeclared = @(Get-ChildItem (Join-Path $Root '.github' 'scripts') -Filter '*.ps1' |
        Where-Object { $_.Name -ne 'Find-UnwrittenStepOutputs.ps1' } |
        Where-Object { (Get-Content -Raw -LiteralPath $_.FullName) -match 'GITHUB_OUTPUT' } |
        Where-Object { -not (Get-ScriptDeclaredOutput -Path $_.FullName) } | ForEach-Object Name)
    $undeclared | Should -BeNullOrEmpty
  }

  It 'names only outputs its writer spells out somewhere besides the declaration' {
    $Declarations.Count | Should -BeGreaterThan 0
    $stale = @($Declarations | Where-Object { $_.Rest -notmatch "(?<![\w-])$([regex]::Escape($_.Name))(?![\w-])" } | ForEach-Object { "$($_.File): $($_.Name)" })
    $stale | Should -BeNullOrEmpty
  }
}

Describe 'Third-party action outputs' {
  It 'lists only actions a workflow uses' {
    $uses = (Get-ChildItem (Join-Path $Root '.github' 'workflows') -Filter '*.yml' | ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName }) -join "`n"
    $unused = @($ActionOutputs.Keys | Where-Object { $uses -notmatch "(?i)uses:\s*$([regex]::Escape($_))@" })
    $unused | Should -BeNullOrEmpty
  }
}

Describe 'The repository' {
  It 'reads no step output that its step never writes' {
    $found = @(Find-RepositoryUnwrittenStepOutput -Root $Root | ForEach-Object { "$($_.File) $($_.Job): steps.$($_.Step).outputs.$($_.Output) ($($_.Reason))" })
    $found | Should -BeNullOrEmpty
  }
}

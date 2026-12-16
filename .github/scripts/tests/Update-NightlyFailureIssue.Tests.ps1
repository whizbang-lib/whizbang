# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A nightly workflow nobody watches must say when it fails. Update-NightlyFailureIssue.ps1 keeps one open issue per
# nightly check, labeled ci-nightly: a failing run opens it or rewrites it with the latest run and report, a passing run
# closes it. The same shape as the settings-drift issue (Test-SettingsDrift.ps1).

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:ScriptPath = Join-Path $Root '.github' 'scripts' 'Update-NightlyFailureIssue.ps1'
  . $ScriptPath -Repository o/r -Title t -Outcome success
}

Describe 'Format-NightlyIssueBody' {
  It 'names the workflow, links the run and carries the report' {
    $body = Format-NightlyIssueBody -Workflow 'Samples with native AOT' -RunUrl 'https://example.test/run/1' -Report '| a | b |' -Resolution 'Fix it.'
    $body | Should -Match '\*\*Samples with native AOT\*\* failed'
    $body | Should -Match '\[run\]\(https://example\.test/run/1\)'
    $body | Should -Match '\| a \| b \|'
    $body | Should -Match 'Fix it\.'
    $body | Should -Match 'closes itself on the first nightly run that passes'
  }

  It 'says the run wrote no report when there is none' {
    Format-NightlyIssueBody -Workflow w -RunUrl u -Report '' | Should -Match 'wrote no report'
  }

  It 'cuts a report that would push the body past what GitHub accepts' {
    $body = Format-NightlyIssueBody -Workflow w -RunUrl u -Report ('x' * 70000)
    $body.Length | Should -BeLessThan 65536
    $body | Should -Match 'report cut at'
  }
}

Describe 'Get-LabelDefinition' {
  It 'reads ci-nightly from .github/labels.txt, so the label the alert creates is the committed one' {
    $label = Get-LabelDefinition -Name 'ci-nightly'
    $label.Name | Should -Be 'ci-nightly'
    $label.Color | Should -Match '^[0-9a-f]{6}$'
    $label.Description | Should -Not -BeNullOrEmpty
  }

  It 'throws for a label the file does not define' {
    { Get-LabelDefinition -Name 'no-such-label' } | Should -Throw '*no-such-label*'
  }
}

Describe 'Update-NightlyFailureIssue' {
  BeforeEach {
    $script:gh = [System.Collections.Generic.List[string]]::new()
    $script:open = @()
    Mock Invoke-Gh { $script:gh.Add(($args -join ' ')); if ($args[0] -eq 'issue' -and $args[1] -eq 'list') { return ($script:open | ConvertTo-Json -AsArray) } }
  }

  It 'opens one issue labeled ci-nightly on a failure when none is open, creating the label first' {
    Update-NightlyFailureIssue -Repository o/r -Title 'Nightly: x fails' -Label ci-nightly -Outcome failure -Body 'b'
    $creates = @($gh | Where-Object { $_ -like 'issue create*' })
    $creates.Count | Should -Be 1
    $creates[0] | Should -Match '--label ci-nightly'
    $creates[0] | Should -Match '--title Nightly: x fails'
    $labelAt = [array]::IndexOf($gh.ToArray(), @($gh | Where-Object { $_ -like 'label create ci-nightly*' })[0])
    $labelAt | Should -BeGreaterOrEqual 0
    $labelAt | Should -BeLessThan ([array]::IndexOf($gh.ToArray(), $creates[0]))
  }

  It 'rewrites the open issue on a failure instead of opening another' {
    $script:open = @(@{ number = 7; title = 'Nightly: x fails' })
    Update-NightlyFailureIssue -Repository o/r -Title 'Nightly: x fails' -Label ci-nightly -Outcome failure -Body 'b'
    @($gh | Where-Object { $_ -like 'issue create*' }).Count | Should -Be 0
    @($gh | Where-Object { $_ -like 'issue edit 7*' }).Count | Should -Be 1
  }

  It 'ignores an open issue whose title only resembles this one' {
    $script:open = @(@{ number = 8; title = 'Nightly: x fails on Windows' })
    Update-NightlyFailureIssue -Repository o/r -Title 'Nightly: x fails' -Label ci-nightly -Outcome failure -Body 'b'
    @($gh | Where-Object { $_ -like 'issue edit*' }).Count | Should -Be 0
    @($gh | Where-Object { $_ -like 'issue create*' }).Count | Should -Be 1
  }

  It 'closes the open issue on a passing run, linking it' {
    $script:open = @(@{ number = 7; title = 'Nightly: x fails' })
    Update-NightlyFailureIssue -Repository o/r -Title 'Nightly: x fails' -Label ci-nightly -Outcome success -RunUrl 'https://example.test/run/2'
    $close = @($gh | Where-Object { $_ -like 'issue close 7*' })
    $close.Count | Should -Be 1
    $close[0] | Should -Match 'https://example\.test/run/2'
  }

  It 'does nothing on a passing run with no issue open' {
    Update-NightlyFailureIssue -Repository o/r -Title 'Nightly: x fails' -Label ci-nightly -Outcome success
    @($gh | Where-Object { $_ -notlike 'issue list*' }).Count | Should -Be 0
  }

  It 'does nothing for an outcome of <outcome>, which says nothing about the check' -ForEach @(@{ outcome = 'cancelled' }, @{ outcome = 'skipped' }, @{ outcome = '' }) {
    $script:open = @(@{ number = 7; title = 'Nightly: x fails' })
    Update-NightlyFailureIssue -Repository o/r -Title 'Nightly: x fails' -Label ci-nightly -Outcome $outcome -Body 'b'
    $gh.Count | Should -Be 0
  }
}

Describe 'Invoke-Gh' {
  It 'returns the output of a call that succeeds' {
    Mock gh { 'ok'; $global:LASTEXITCODE = 0 }
    Invoke-Gh issue list | Should -Be 'ok'
  }

  It 'throws, naming the call, when gh fails' {
    Mock gh { 'boom'; $global:LASTEXITCODE = 1 }
    { Invoke-Gh issue list } | Should -Throw '*gh issue list failed (exit 1)*boom*'
  }
}

# The script as the workflow runs it, against a stand-in gh on PATH that records its calls.
Describe 'Update-NightlyFailureIssue.ps1 run as a script' -Skip:$IsWindows {
  BeforeAll {
    $script:Bin = Join-Path $TestDrive 'bin'
    New-Item -ItemType Directory -Force -Path $Bin | Out-Null
    $script:CallLog = Join-Path $TestDrive 'calls.txt'
    $gh = Join-Path $Bin 'gh'
    Set-Content -LiteralPath $gh -Value "#!/bin/sh`necho `"`$*`" >> '$CallLog'`ncase `"`$1 `$2`" in 'issue list') echo '[]' ;; esac`nexit 0"
    chmod +x $gh
    function script:Invoke-Script([string[]]$Arguments) {
      Remove-Item -LiteralPath $CallLog -ErrorAction SilentlyContinue
      $saved = $env:PATH
      $env:PATH = "$Bin$([System.IO.Path]::PathSeparator)$saved"
      try { & pwsh -NoProfile -File $ScriptPath @Arguments 2>&1 | Out-Null; return $LASTEXITCODE }
      finally { $env:PATH = $saved }
    }
  }

  It 'opens the issue with the report file as its body on a failure' {
    $report = Join-Path $TestDrive 'summary.md'
    Set-Content -LiteralPath $report -Value '| sample-in-report | **fails** |'
    Invoke-Script @('-Repository', 'o/r', '-Title', 'Nightly: x fails', '-Outcome', 'failure', '-Workflow', 'W', '-RunUrl', 'u', '-ReportPath', $report) |
      Should -Be 0
    $calls = Get-Content -Raw $CallLog
    $calls | Should -Match 'issue create'
    $calls | Should -Match 'sample-in-report'
  }

  It 'opens the issue saying there is no report when the report file is missing' {
    Invoke-Script @('-Repository', 'o/r', '-Title', 'Nightly: x fails', '-Outcome', 'failure', '-ReportPath', (Join-Path $TestDrive 'none.md')) |
      Should -Be 0
    Get-Content -Raw $CallLog | Should -Match 'wrote no report'
  }

  It 'fails when no repository is given' {
    $saved = $env:GITHUB_REPOSITORY
    $env:GITHUB_REPOSITORY = ''
    try { Invoke-Script @('-Title', 't', '-Outcome', 'failure') | Should -Not -Be 0 }
    finally { $env:GITHUB_REPOSITORY = $saved }
  }
}

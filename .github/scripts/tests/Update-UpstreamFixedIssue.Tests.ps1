# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The weekly upstream check (upstream-workarounds.yml) asks GitHub about every reference in
# .github/upstream-workarounds.txt and, for each one fixed upstream (an issue closed as completed, a pull request
# merged), opens one issue labeled upstream-fixed or rewrites the one already open. No test here reaches GitHub: the
# API and gh are mocked, or replaced on PATH by a stand-in that records its calls.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:ScriptPath = Join-Path $Root '.github' 'scripts' 'Update-UpstreamFixedIssue.ps1'
  . $ScriptPath

  function script:Entry([string]$Reference, [string]$Path, [string]$Remove = 'the workaround') {
    [pscustomobject]@{ Reference = $Reference; Path = $Path; Remove = $Remove; Line = 1 }
  }
  function script:Issue([hashtable]$Fields) {
    $base = @{ state = 'open'; state_reason = $null; title = 'A defect'; html_url = 'https://github.com/o/r/issues/1'; closed_at = $null; milestone = $null }
    foreach ($k in $Fields.Keys) { $base[$k] = $Fields[$k] }
    return ($base | ConvertTo-Json -Depth 5)
  }
}

Describe 'ConvertTo-UpstreamStatus' {
  It 'reads an issue closed as completed as fixed, with its date and milestone' {
    $s = ConvertTo-UpstreamStatus -Reference 'o/r#1' -Json (Issue @{ state = 'closed'; state_reason = 'completed'; closed_at = '2026-10-02T20:25:11Z'; milestone = @{ title = '12.0-preview1' } })
    $s.Fixed | Should -BeTrue
    $s.Kind | Should -Be 'issue'
    $s.Resolution | Should -Be 'closed as completed on 2026-10-02 (milestone 12.0-preview1)'
    $s.Title | Should -Be 'A defect'
    $s.FixedAt | Should -Be ([datetimeoffset]'2026-10-02T20:25:11Z')
  }

  It 'reads an issue closed as <reason> as not fixed' -ForEach @(@{ reason = 'not_planned' }, @{ reason = 'duplicate' }, @{ reason = $null }) {
    $s = ConvertTo-UpstreamStatus -Reference 'o/r#1' -Json (Issue @{ state = 'closed'; state_reason = $reason; closed_at = '2026-10-02T00:00:00Z' })
    $s.Fixed | Should -BeFalse
    $s.Resolution | Should -Match '^closed'
  }

  It 'reads an open issue as not fixed' {
    $s = ConvertTo-UpstreamStatus -Reference 'o/r#1' -Json (Issue @{})
    $s.Fixed | Should -BeFalse
    $s.Resolution | Should -Be 'open'
  }

  It 'reads a merged pull request as fixed, with its merge date' {
    $s = ConvertTo-UpstreamStatus -Reference 'o/r#2' -Json (Issue @{ state = 'closed'; pull_request = @{ merged_at = '2026-12-20T10:00:00Z' } })
    $s.Fixed | Should -BeTrue
    $s.Kind | Should -Be 'pull request'
    $s.Resolution | Should -Be 'merged on 2026-12-20'
    $s.FixedAt | Should -Be ([datetimeoffset]'2026-12-20T10:00:00Z')
  }

  It 'gives no fix time for a reference that is not fixed' {
    (ConvertTo-UpstreamStatus -Reference 'o/r#3' -Json (Issue @{ state = 'open' })).FixedAt | Should -BeNullOrEmpty
  }

  It 'reads a pull request closed without merging, and an open one, as not fixed' {
    (ConvertTo-UpstreamStatus -Reference 'o/r#2' -Json (Issue @{ state = 'closed'; closed_at = '2026-12-20T10:00:00Z'; pull_request = @{ merged_at = $null } })).Resolution |
      Should -Be 'closed without merging'
    $open = ConvertTo-UpstreamStatus -Reference 'o/r#2' -Json (Issue @{ pull_request = @{ merged_at = $null } })
    $open.Fixed | Should -BeFalse
    $open.Kind | Should -Be 'pull request'
    $open.Resolution | Should -Be 'open'
  }

  It 'reads an answer that leaves out state_reason or merged_at as not fixed' {
    (ConvertTo-UpstreamStatus -Reference 'o/r#1' -Json '{"state":"closed","closed_at":"2026-01-02T00:00:00Z","title":"t","html_url":"u"}').Resolution |
      Should -Be 'closed on 2026-01-02'
    (ConvertTo-UpstreamStatus -Reference 'o/r#2' -Json '{"state":"open","title":"t","html_url":"u","pull_request":{"url":"x"}}').Fixed |
      Should -BeFalse
  }

  It 'throws on an answer that is not an issue, rather than reading it as open' -ForEach @(
    @{ json = '{"message":"Not Found"}' }
    @{ json = 'not json' }
    @{ json = '' }
    @{ json = '{"state":"weird"}' }
  ) {
    { ConvertTo-UpstreamStatus -Reference 'o/r#1' -Json $json } | Should -Throw '*o/r#1*'
  }
}

Describe 'Format-UpstreamDate' {
  It 'takes the date of a parsed timestamp in UTC' {
    Format-UpstreamDate ([datetime]::new(2026, 10, 2, 23, 0, 0, [DateTimeKind]::Utc)) | Should -Be '2026-10-02'
  }

  It 'takes the date part of a timestamp left as text' {
    Format-UpstreamDate '2026-10-02T20:25:11Z' | Should -Be '2026-10-02'
  }

  It 'returns nothing for a missing timestamp' {
    Format-UpstreamDate $null | Should -Be ''
  }
}

Describe 'Get-UpstreamStatus' {
  It 'asks the issues endpoint, which answers for issues and pull requests alike' {
    Mock Invoke-UpstreamApi { Issue @{} }
    (Get-UpstreamStatus -Reference 'dotnet/efcore#38625').Reference | Should -Be 'dotnet/efcore#38625'
    Should -Invoke Invoke-UpstreamApi -Times 1 -ParameterFilter { $Endpoint -eq 'repos/dotnet/efcore/issues/38625' }
  }
}

Describe 'Format-UpstreamFixedIssueBody' {
  BeforeAll {
    $script:Status = [pscustomobject]@{
      Reference = 'dotnet/efcore#38625'; Kind = 'issue'; Fixed = $true; Title = 'Null `collection` @someone'
      Url = 'https://github.com/dotnet/efcore/issues/38625'; Resolution = 'closed as completed on 2026-10-02'
    }
    $script:Body = Format-UpstreamFixedIssueBody -Status $Status -Entries @((Entry 'dotnet/efcore#38625' 'src/A.cs' 'the class'), (Entry 'dotnet/efcore#38625' 'src/B/' 'the calls'))
  }

  It 'starts with the marker that finds the issue again' {
    ($Body -split "`n")[0] | Should -Be '<!-- upstream-fixed: dotnet/efcore#38625 -->'
  }

  It 'says how upstream resolved it, in code spans that create no cross-reference on the upstream issue' {
    $Body | Should -Match 'issue `dotnet/efcore#38625` was closed as completed on 2026-10-02'
    $Body | Should -Match '`https://github\.com/dotnet/efcore/issues/38625`'
    $Body | Should -Not -Match '\]\(https://github\.com/dotnet'
  }

  It 'quotes the upstream title so it cannot break out of its code span or mention anyone' {
    $Body | Should -Match "``Null 'collection' @someone``"
  }

  It 'names every path and what to remove there' {
    $Body | Should -Match '\| `src/A\.cs` \| the class \|'
    $Body | Should -Match '\| `src/B/` \| the calls \|'
  }

  It 'asks for a release Whizbang can take before anything is removed' {
    $Body | Should -Match 'release Whizbang can take'
  }
}

Describe 'Update-UpstreamFixedIssue' {
  BeforeEach {
    $script:gh = [System.Collections.Generic.List[string]]::new()
    $script:listed = @()
    Mock Invoke-Gh {
      $script:gh.Add(($args -join ' '))
      if ($args[0] -eq 'issue' -and $args[1] -eq 'list') { return (@($script:listed) | ConvertTo-Json -AsArray -Depth 5) }
    }
    $script:Marker = '<!-- upstream-fixed: o/r#1 -->'
  }

  It 'opens one issue with the label, creating the label first, when none exists' {
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nb" -Label upstream-fixed | Should -Be 'opened'
    $creates = @($gh | Where-Object { $_ -like 'issue create*' })
    $creates.Count | Should -Be 1
    $creates[0] | Should -Match '--title Upstream fix: o/r#1'
    $creates[0] | Should -Match '--label upstream-fixed'
    $labelAt = [array]::IndexOf($gh.ToArray(), @($gh | Where-Object { $_ -like 'label create upstream-fixed*' })[0])
    $labelAt | Should -BeGreaterOrEqual 0
    $labelAt | Should -BeLessThan ([array]::IndexOf($gh.ToArray(), $creates[0]))
  }

  It 'lists open and closed issues with the label, not a search the index may lag on' {
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body $Marker -Label upstream-fixed | Out-Null
    $gh[0] | Should -Match '^issue list -R w/w --state all --label upstream-fixed'
    $gh[0] | Should -Not -Match '--search'
  }

  It 'rewrites the open issue its marker finds instead of opening another' {
    $script:listed = @(@{ number = 7; state = 'OPEN'; title = 'renamed by a maintainer'; body = "$Marker`nold" })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nnew" -Label upstream-fixed | Should -Be 'updated #7'
    @($gh | Where-Object { $_ -like 'issue create*' }).Count | Should -Be 0
    @($gh | Where-Object { $_ -like 'issue edit 7 *' }).Count | Should -Be 1
  }

  It 'finds the open issue by its exact title when the marker was edited out' {
    $script:listed = @(@{ number = 8; state = 'OPEN'; title = 'Upstream fix: o/r#1'; body = 'edited' })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body $Marker -Label upstream-fixed | Should -Be 'updated #8'
  }

  It 'leaves an open issue whose body is already current alone' {
    $script:listed = @(@{ number = 7; state = 'OPEN'; title = 't'; body = "$Marker`nsame" })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nsame" -Label upstream-fixed | Should -Be 'unchanged #7'
    @($gh | Where-Object { $_ -notlike 'issue list*' }).Count | Should -Be 0
  }

  It 'asks the listing for when each issue was opened' {
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body $Marker -Label upstream-fixed | Out-Null
    $gh[0] | Should -Match 'createdAt'
  }

  It 'leaves a closed issue closed when it was opened for this fix: closing it was a maintainer''s decision' {
    $script:listed = @(@{ number = 9; state = 'CLOSED'; title = 't'; body = "$Marker`nb"; createdAt = '2026-10-05T00:00:00Z' })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nnew" -Label upstream-fixed -FixedAt ([datetimeoffset]'2026-10-02T20:25:11Z') |
      Should -Be 'closed #9 left alone'
    @($gh | Where-Object { $_ -notlike 'issue list*' }).Count | Should -Be 0
  }

  It 'opens a new issue when upstream reopened and closed again after the last one was opened' {
    $script:listed = @(
      @{ number = 9; state = 'CLOSED'; title = 't'; body = "$Marker`nb"; createdAt = '2026-10-05T00:00:00Z' },
      @{ number = 4; state = 'CLOSED'; title = 't'; body = "$Marker`nb"; createdAt = '2026-01-05T00:00:00Z' })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nnew" -Label upstream-fixed -FixedAt ([datetimeoffset]'2026-11-30T08:00:00Z') |
      Should -Be 'opened: upstream closed again after #9 was opened'
    @($gh | Where-Object { $_ -like 'issue create*' }).Count | Should -Be 1
  }

  It 'leaves a closed issue closed and opens no duplicate: closing it was a maintainer''s decision' {
    $script:listed = @(@{ number = 9; state = 'CLOSED'; title = 't'; body = "$Marker`nb" })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nnew" -Label upstream-fixed | Should -Be 'closed #9 left alone'
    @($gh | Where-Object { $_ -notlike 'issue list*' }).Count | Should -Be 0
  }

  It 'prefers the open issue when a closed one carries the same marker' {
    $script:listed = @(@{ number = 9; state = 'CLOSED'; title = 't'; body = $Marker }, @{ number = 10; state = 'OPEN'; title = 't'; body = $Marker })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body "$Marker`nnew" -Label upstream-fixed | Should -Be 'updated #10'
  }

  It 'ignores an issue whose marker names a reference that only starts like this one' {
    $script:listed = @(@{ number = 11; state = 'OPEN'; title = 'Upstream fix: o/r#12'; body = '<!-- upstream-fixed: o/r#12 -->' })
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body $Marker -Label upstream-fixed | Should -Be 'opened'
  }

  It 'treats an empty listing as no issue' {
    Mock Invoke-Gh { $script:gh.Add(($args -join ' ')); if ($args[1] -eq 'list') { return '' } }
    Update-UpstreamFixedIssue -Repository w/w -Reference 'o/r#1' -Body $Marker -Label upstream-fixed | Should -Be 'opened'
  }
}

Describe 'Invoke-UpstreamWorkaroundCheck' {
  BeforeEach {
    $script:updates = [System.Collections.Generic.List[object]]::new()
    Mock Update-UpstreamFixedIssue { $script:updates.Add([pscustomobject]@{ Reference = $Reference; Body = $Body }); 'opened' }
    Mock Get-UpstreamStatus {
      switch ($Reference) {
        'o/r#1' { [pscustomobject]@{ Reference = $Reference; Kind = 'issue'; Fixed = $true; Title = 't'; Url = 'u'; Resolution = 'closed as completed on 2026-01-01'; FixedAt = [datetimeoffset]'2026-01-01T00:00:00Z' } }
        'o/r#2' { [pscustomobject]@{ Reference = $Reference; Kind = 'issue'; Fixed = $false; Title = 't'; Url = 'u'; Resolution = 'open'; FixedAt = $null } }
        default { throw "gh api repos/x failed (exit 1): HTTP 502" }
      }
    }
  }

  It 'asks once per reference and opens one issue per fixed reference, naming all its paths' {
    $entries = @((Entry 'o/r#1' 'a.cs'), (Entry 'O/R#1' 'b.cs'), (Entry 'o/r#2' 'c.cs'))
    $results = @(Invoke-UpstreamWorkaroundCheck -Repository w/w -Entries $entries -Label upstream-fixed)
    Should -Invoke Get-UpstreamStatus -Times 2 -Exactly
    $updates.Count | Should -Be 1
    $updates[0].Body | Should -Match '`a\.cs`'
    $updates[0].Body | Should -Match '`b\.cs`'
    ($results | Where-Object Reference -eq 'o/r#1').Outcome | Should -Be 'fixed upstream (closed as completed on 2026-01-01): opened'
    ($results | Where-Object Reference -eq 'o/r#2').Outcome | Should -Be 'not fixed (open)'
    @($results | Where-Object Failed).Count | Should -Be 0
  }

  It 'reports a failed API call as a failure, never as still open, and carries on with the rest' {
    $results = @(Invoke-UpstreamWorkaroundCheck -Repository w/w -Entries @((Entry 'o/r#3' 'a.cs'), (Entry 'o/r#1' 'b.cs')) -Label upstream-fixed)
    $failed = @($results | Where-Object Failed)
    $failed.Count | Should -Be 1
    $failed[0].Reference | Should -Be 'o/r#3'
    $failed[0].Outcome | Should -Match 'HTTP 502'
    $updates.Count | Should -Be 1
  }

  It 'reports a failed issue write as a failure' {
    Mock Update-UpstreamFixedIssue { throw 'gh issue create failed (exit 1): forbidden' }
    $results = @(Invoke-UpstreamWorkaroundCheck -Repository w/w -Entries @(Entry 'o/r#1' 'a.cs') -Label upstream-fixed)
    $results[0].Failed | Should -BeTrue
    $results[0].Outcome | Should -Match 'forbidden'
  }

  It 'writes nothing with -ReportOnly, saying what it would do' {
    $results = @(Invoke-UpstreamWorkaroundCheck -Repository w/w -Entries @(Entry 'o/r#1' 'a.cs') -Label upstream-fixed -ReportOnly)
    $updates.Count | Should -Be 0
    $results[0].Outcome | Should -Match 'report only, no issue written'
  }

  It 'reports a list line it cannot read as a failure' {
    $bad = [pscustomobject]@{ Reference = $null; Path = $null; Remove = $null; Line = 4 }
    $results = @(Invoke-UpstreamWorkaroundCheck -Repository w/w -Entries @($bad) -Label upstream-fixed)
    $results[0].Failed | Should -BeTrue
    $results[0].Outcome | Should -Match 'line 4'
  }
}

Describe 'Get-LabelDefinition' {
  It 'reads upstream-fixed from .github/labels.txt, so the label the check creates is the committed one' {
    $label = Get-LabelDefinition -Name 'upstream-fixed'
    $label.Color | Should -Match '^[0-9a-f]{6}$'
    $label.Description | Should -Not -BeNullOrEmpty
  }

  It 'throws for a label the file does not define' {
    { Get-LabelDefinition -Name 'no-such-label' } | Should -Throw '*no-such-label*'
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

# The API layer and the script as the workflow runs it, against a stand-in gh on PATH: it answers `gh api` from files
# named after the endpoint and records every other call.
Describe 'Update-UpstreamFixedIssue.ps1 against a stand-in gh' -Skip:$IsWindows {
  BeforeAll {
    $script:Bin = Join-Path $TestDrive 'bin'
    $script:Answers = Join-Path $TestDrive 'answers'
    New-Item -ItemType Directory -Force -Path $Bin, $Answers | Out-Null
    $script:CallLog = Join-Path $TestDrive 'calls.txt'
    $stub = @"
#!/bin/sh
echo "`$*" >> '$CallLog'
if [ "`$1" = api ]; then
  f='$Answers'/`$(echo "`$2" | tr '/' '_')
  if [ -f "`$f" ]; then cat "`$f"; exit 0; fi
  echo 'gh: Not Found (HTTP 404)' >&2; exit 1
fi
case "`$1 `$2" in 'issue list') echo '[]' ;; esac
exit 0
"@
    Set-Content -LiteralPath (Join-Path $Bin 'gh') -Value $stub
    chmod +x (Join-Path $Bin 'gh')
    Set-Content -LiteralPath (Join-Path $Answers 'repos_o_r_issues_1') -Value (Issue @{ state = 'closed'; state_reason = 'completed'; closed_at = '2026-01-01T00:00:00Z' })
    Set-Content -LiteralPath (Join-Path $Answers 'repos_o_r_issues_2') -Value (Issue @{})
    function script:Invoke-WithStub([scriptblock]$Block) {
      Remove-Item -LiteralPath $CallLog -ErrorAction SilentlyContinue
      $saved = $env:PATH
      $env:PATH = "$Bin$([System.IO.Path]::PathSeparator)$saved"
      $env:GH_API_ATTEMPTS = '1'
      try { & $Block } finally { $env:PATH = $saved; Remove-Item Env:GH_API_ATTEMPTS }
    }
    function script:Write-List([string]$Text) {
      $path = Join-Path $TestDrive 'list.txt'
      Set-Content -LiteralPath $path -Value $Text
      return $path
    }
  }

  It 'Invoke-UpstreamApi returns the API answer' {
    Invoke-WithStub { Invoke-UpstreamApi -Endpoint 'repos/o/r/issues/2' } | Should -Match '"state"'
  }

  It 'Invoke-UpstreamApi throws with the error when the call fails' {
    { Invoke-WithStub { Invoke-UpstreamApi -Endpoint 'repos/o/r/issues/404' } } | Should -Throw '*repos/o/r/issues/404*HTTP 404*'
  }

  It 'opens an issue for a fixed reference and exits 0' {
    $list = Write-List "# c`no/r#1 | a.cs | the thing`no/r#2 | b.cs | other"
    $out = Invoke-WithStub { & pwsh -NoProfile -File $ScriptPath -Repository w/w -List $list }
    $LASTEXITCODE | Should -Be 0
    ($out -join "`n") | Should -Match 'o/r#1: fixed upstream'
    ($out -join "`n") | Should -Match 'o/r#2: not fixed \(open\)'
    $calls = Get-Content -Raw $CallLog
    $calls | Should -Match 'issue create -R w/w --title Upstream fix: o/r#1'
    $calls | Should -Not -Match 'Upstream fix: o/r#2'
  }

  It 'exits 1 with an error when a reference cannot be read' {
    $list = Write-List 'o/r#404 | a.cs | x'
    $out = Invoke-WithStub { & pwsh -NoProfile -File $ScriptPath -Repository w/w -List $list }
    $LASTEXITCODE | Should -Be 1
    ($out -join "`n") | Should -Match '::error::o/r#404: .*HTTP 404'
  }

  It 'writes no issue with -ReportOnly' {
    $list = Write-List 'o/r#1 | a.cs | x'
    Invoke-WithStub { & pwsh -NoProfile -File $ScriptPath -Repository w/w -List $list -ReportOnly } | Out-Null
    $LASTEXITCODE | Should -Be 0
    Get-Content -Raw $CallLog | Should -Not -Match 'issue create'
  }

  It 'fails when no repository is given' {
    $saved = $env:GITHUB_REPOSITORY
    $env:GITHUB_REPOSITORY = ''
    try {
      & pwsh -NoProfile -File $ScriptPath -List (Write-List 'o/r#1 | a.cs | x') 2>&1 | Out-Null
      $LASTEXITCODE | Should -Not -Be 0
    } finally { $env:GITHUB_REPOSITORY = $saved }
  }
}

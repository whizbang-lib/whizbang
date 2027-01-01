# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Every workaround for an upstream defect is listed in .github/upstream-workarounds.txt and marked in its code, so the
# weekly upstream check (upstream-workarounds.yml) can say when one can go. Test-UpstreamWorkarounds.ps1 keeps the list
# and the markers in step; the last Describe runs it on the repository itself, which is what enforces it.
#
# The marker is never written out whole in this file: the check reads every tracked file, this one included, so a
# fixture marker here would be a finding. $script:M is the marker's keyword.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:ScriptPath = Join-Path $Root '.github' 'scripts' 'Test-UpstreamWorkarounds.ps1'
  . $ScriptPath
  $script:M = 'upstream-' + 'workaround:'

  function script:Entry([string]$Reference, [string]$Path, [int]$Line = 1) {
    [pscustomobject]@{ Reference = $Reference; Path = $Path; Remove = 'it'; Line = $Line }
  }
  function script:Marker([string]$Reference, [string]$Path, [int]$Line = 1) {
    [pscustomobject]@{ Reference = $Reference; Path = $Path; Line = $Line }
  }
}

Describe 'Read-UpstreamWorkaroundList' {
  It 'reads a line as reference, path and what to remove, skipping comments and blank lines' {
    $text = "# header`n`n  # indented comment`nChilliCream/graphql-platform#10566 | src/A/buildTransitive/ | the trimming roots`n"
    $rows = @(Read-UpstreamWorkaroundList -Text $text)
    $rows.Count | Should -Be 1
    $rows[0].Reference | Should -Be 'ChilliCream/graphql-platform#10566'
    $rows[0].Path | Should -Be 'src/A/buildTransitive/'
    $rows[0].Remove | Should -Be 'the trimming roots'
    $rows[0].Line | Should -Be 4
  }

  It 'reads Windows line endings' {
    $rows = @(Read-UpstreamWorkaroundList -Text "# h`r`ndotnet/efcore#1 | a.cs | x`r`n")
    $rows[0].Remove | Should -Be 'x'
    $rows[0].Line | Should -Be 2
  }

  It 'returns a line it cannot read with no reference: <case>' -ForEach @(
    @{ case = 'two fields'; line = 'dotnet/efcore#1 | a.cs' }
    @{ case = 'four fields'; line = 'dotnet/efcore#1 | a.cs | x | y' }
    @{ case = 'no number'; line = 'dotnet/efcore | a.cs | x' }
    @{ case = 'a URL for a reference'; line = 'https://github.com/dotnet/efcore/issues/1 | a.cs | x' }
    @{ case = 'number zero'; line = 'dotnet/efcore#0 | a.cs | x' }
    @{ case = 'an empty path'; line = 'dotnet/efcore#1 |  | x' }
    @{ case = 'an absolute path'; line = 'dotnet/efcore#1 | /src/a.cs | x' }
    @{ case = 'a backslash path'; line = 'dotnet/efcore#1 | src\a.cs | x' }
    @{ case = 'a path leaving the repository'; line = 'dotnet/efcore#1 | src/../../a.cs | x' }
    @{ case = 'nothing to remove'; line = 'dotnet/efcore#1 | a.cs |  ' }
  ) {
    $rows = @(Read-UpstreamWorkaroundList -Text "# h`n$line")
    $rows.Count | Should -Be 1
    $rows[0].Reference | Should -BeNullOrEmpty
    $rows[0].Line | Should -Be 2
  }
}

Describe 'Get-UpstreamWorkaroundMarker' {
  It 'reads each marker in git grep -z output, in any comment syntax' {
    $lines = @(
      "src/A.cs`0" + "12`0" + "  // $M dotnet/efcore#38625"
      "src/b.targets`0" + "4`0" + "  <!-- $M ChilliCream/graphql-platform#10566"
      "x.sql`0" + "1`0" + "-- ${M}DapperLib/DapperAOT#251 and $M dotnet/efcore#2"
    )
    $markers = @(Get-UpstreamWorkaroundMarker -GrepOutput $lines)
    $markers.Count | Should -Be 4
    $markers[0].Reference | Should -Be 'dotnet/efcore#38625'
    $markers[0].Path | Should -Be 'src/A.cs'
    $markers[0].Line | Should -Be 12
    $markers[1].Reference | Should -Be 'ChilliCream/graphql-platform#10566'
    $markers[2].Reference | Should -Be 'DapperLib/DapperAOT#251'
    $markers[3].Reference | Should -Be 'dotnet/efcore#2'
    $markers[3].Path | Should -Be 'x.sql'
  }

  It 'ignores the keyword when no reference follows it (prose that names the format)' {
    @(Get-UpstreamWorkaroundMarker -GrepOutput @("a.md`0" + "3`0" + "the marker is ``$M owner/repo#n``")).Count | Should -Be 0
  }

  It 'ignores output it cannot split into path, line and text' {
    @(Get-UpstreamWorkaroundMarker -GrepOutput @('garbage', '')).Count | Should -Be 0
  }
}

Describe 'Find-UpstreamWorkaroundProblem' {
  BeforeAll {
    $script:AllExist = { param([string]$Path) $true }
  }

  It 'finds nothing when every listed reference is marked under its path and every marker is listed' {
    $entries = @((Entry 'o/r#1' 'src/A/'), (Entry 'o/r#2' 'src/B.cs' 2))
    $markers = @((Marker 'o/r#1' 'src/A/x.cs'), (Marker 'o/r#1' 'src/A/sub/y.xml'), (Marker 'o/r#2' 'src/B.cs'))
    @(Find-UpstreamWorkaroundProblem -Entries $entries -Markers $markers -PathExists $AllExist) | Should -BeNullOrEmpty
  }

  It 'accepts a directory listed without its trailing slash' {
    @(Find-UpstreamWorkaroundProblem -Entries @(Entry 'o/r#1' 'src/A') -Markers @(Marker 'o/r#1' 'src/A/x.cs') -PathExists $AllExist) |
      Should -BeNullOrEmpty
  }

  It 'compares references ignoring case, as GitHub does' {
    @(Find-UpstreamWorkaroundProblem -Entries @(Entry 'O/R#1' 'a.cs') -Markers @(Marker 'o/r#1' 'a.cs') -PathExists $AllExist) |
      Should -BeNullOrEmpty
  }

  It 'names a line it cannot read' {
    $bad = [pscustomobject]@{ Reference = $null; Path = $null; Remove = $null; Line = 7 }
    $problems = @(Find-UpstreamWorkaroundProblem -Entries @($bad) -Markers @() -PathExists $AllExist)
    $problems.Count | Should -Be 1
    $problems[0] | Should -Match 'line 7 is not'
  }

  It 'names a reference and path listed twice' {
    $problems = @(Find-UpstreamWorkaroundProblem -Entries @((Entry 'o/r#1' 'a.cs' 3), (Entry 'o/r#1' 'a.cs' 5)) -Markers @(Marker 'o/r#1' 'a.cs') -PathExists $AllExist)
    $problems.Count | Should -Be 1
    $problems[0] | Should -Match 'more than once \(lines 3 and 5\)'
  }

  It 'names a listed path that no longer exists, and does not also ask for its marker' {
    $problems = @(Find-UpstreamWorkaroundProblem -Entries @(Entry 'o/r#1' 'gone.cs' 4) -Markers @() -PathExists { param([string]$Path) $false })
    $problems.Count | Should -Be 1
    $problems[0] | Should -Match 'line 4 lists gone\.cs, which does not exist'
  }

  It 'names a listed reference with no marker under its path' {
    $problems = @(Find-UpstreamWorkaroundProblem -Entries @(Entry 'o/r#1' 'src/A/' 2) -Markers @(Marker 'o/r#1' 'src/AB/x.cs') -PathExists $AllExist)
    $problems | Should -Contain ".github/upstream-workarounds.txt line 2: nothing under src/A/ carries the marker '$M o/r#1'. Mark the workaround's code, or correct the path."
  }

  It 'names a marker whose reference the list does not name' {
    $problems = @(Find-UpstreamWorkaroundProblem -Entries @() -Markers @(Marker 'o/r#9' 'src/x.cs' 12) -PathExists $AllExist)
    $problems.Count | Should -Be 1
    $problems[0] | Should -Match "src/x\.cs:12 carries '$M o/r#9', which \.github/upstream-workarounds\.txt does not list"
  }

  It 'names a marker of a listed reference in a file outside every path listed for it' {
    $problems = @(Find-UpstreamWorkaroundProblem -Entries @(Entry 'o/r#1' 'src/A/') -Markers @((Marker 'o/r#1' 'src/A/x.cs'), (Marker 'o/r#1' 'samples/y.xml' 3)) -PathExists $AllExist)
    $problems.Count | Should -Be 1
    $problems[0] | Should -Match "samples/y\.xml:3 carries '$M o/r#1', but no path listed for o/r#1 covers it"
  }
}

Describe 'Get-RepositoryUpstreamWorkaroundMarker' {
  BeforeAll {
    $script:Repo = Join-Path $TestDrive 'repo'
    New-Item -ItemType Directory -Force -Path (Join-Path $Repo 'src') | Out-Null
    git -C $Repo init --quiet
    Set-Content -LiteralPath (Join-Path $Repo 'src' 'a.cs') -Value "// $M o/r#1"
    Set-Content -LiteralPath (Join-Path $Repo 'src' 'untracked.cs') -Value "// $M o/r#2"
    Set-Content -LiteralPath (Join-Path $Repo 'upstream-workarounds.txt') -Value "o/r#3 | src/a.cs | x # $M o/r#3"
    git -C $Repo add src/a.cs upstream-workarounds.txt
  }

  It 'reads tracked files only, leaving out the list itself' {
    $markers = @(Get-RepositoryUpstreamWorkaroundMarker -Root $Repo -ListPath 'upstream-workarounds.txt')
    $markers.Count | Should -Be 1
    $markers[0].Reference | Should -Be 'o/r#1'
    $markers[0].Path | Should -Be 'src/a.cs'
  }

  It 'returns nothing when no tracked file carries a marker' {
    $empty = Join-Path $TestDrive 'empty'
    New-Item -ItemType Directory -Force -Path $empty | Out-Null
    git -C $empty init --quiet
    Set-Content -LiteralPath (Join-Path $empty 'a.cs') -Value '// nothing here'
    git -C $empty add a.cs
    @(Get-RepositoryUpstreamWorkaroundMarker -Root $empty -ListPath 'upstream-workarounds.txt') | Should -BeNullOrEmpty
  }

  It 'throws when git cannot read the repository, rather than reporting no markers' {
    { Get-RepositoryUpstreamWorkaroundMarker -Root (Join-Path $TestDrive 'not-a-repo') -ListPath 'x.txt' } | Should -Throw '*git grep failed*'
  }
}

# The script as CI runs it: exit 0 and a summary on a clean repository, exit 1 and every finding otherwise.
Describe 'Test-UpstreamWorkarounds.ps1 run as a script' {
  BeforeAll {
    function script:New-Repo([string]$Name, [string]$List, [hashtable]$Files) {
      $repo = Join-Path $TestDrive $Name
      New-Item -ItemType Directory -Force -Path (Join-Path $repo '.github') | Out-Null
      git -C $repo init --quiet
      Set-Content -LiteralPath (Join-Path $repo '.github' 'upstream-workarounds.txt') -Value $List
      foreach ($key in $Files.Keys) {
        $path = Join-Path $repo $key
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $path) | Out-Null
        Set-Content -LiteralPath $path -Value $Files[$key]
      }
      git -C $repo add -A
      return $repo
    }
  }

  It 'passes a list whose every line is marked, and marks nothing else' {
    $repo = New-Repo 'clean' 'o/r#1 | src/ | x' @{ 'src/a.cs' = "// $M o/r#1" }
    $out = & pwsh -NoProfile -File $ScriptPath -Root $repo
    $LASTEXITCODE | Should -Be 0
    ($out -join "`n") | Should -Match 'Every upstream workaround'
  }

  It 'fails, printing every finding, when the list and the markers disagree' {
    $repo = New-Repo 'dirty' "o/r#1 | src/ | x`no/r#2 | gone/ | y`nnot a line" @{ 'src/a.cs' = "// $M o/r#3" }
    $out = (& pwsh -NoProfile -File $ScriptPath -Root $repo) -join "`n"
    $LASTEXITCODE | Should -Be 1
    $out | Should -Match '::error::.*line 1: nothing under src/'
    $out | Should -Match '::error::.*line 2 lists gone/'
    $out | Should -Match '::error::.*line 3 is not'
    $out | Should -Match "::error::src/a\.cs:1 carries '$M o/r#3'"
  }
}

Describe 'The repository' {
  It 'lists every upstream workaround it marks, and marks every one it lists' {
    $out = & pwsh -NoProfile -File $ScriptPath -Root $Root
    $LASTEXITCODE | Should -Be 0 -Because ($out -join "`n")
  }
}

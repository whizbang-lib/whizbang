# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The version tooling is GitVersion 7 (#2642), and four things have to agree for it to work:
#   - every gittools/actions/gitversion/setup step: the action's v5 installs only GitVersion 7.0.x,
#     so the action major and versionSpec move together (Dependabot's v5 bump failed against 6.2.x);
#   - GitVersion.yml: GitVersion 7 rejects the flat GitVersion 6 layout (GVCONFIG_LAYOUT) and
#     GitVersion 6 rejects the nested one, so the file is in the layout of the installed major;
#   - the command line: GitVersion 7 accepts only POSIX arguments (--config, not /config), and its
#     sampled usage telemetry is turned off in CI with --telemetry-opt-out;
#   - the JSON the steps read: GitVersion 7 renamed PreReleaseTag to PreReleaseLabel and the old
#     PreReleaseLabel to PreReleaseLabelName, and removed CommitsSinceVersionSource. A step reading a
#     v6 name gets null from jq and no error, so the version silently loses its prerelease suffix.
# Any of these drifting alone fails the version step, or worse, the step's fallback.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Workflows = @(Get-ChildItem (Join-Path $Root '.github' 'workflows') -Filter '*.yml' |
      ForEach-Object { [pscustomobject]@{ Name = $_.Name; Lines = @(Get-Content -LiteralPath $_.FullName) } })

  # Each use of the setup action: where it is, its pin, its version comment and its versionSpec.
  $script:SetupSteps = @(foreach ($wf in $Workflows) {
      for ($i = 0; $i -lt $wf.Lines.Count; $i++) {
        if ($wf.Lines[$i] -notmatch 'uses:\s*gittools/actions/gitversion/setup@(\S+)(\s*#\s*(\S+))?') { continue }
        $ref = $Matches[1]; $comment = $Matches[3]
        $spec = $null
        for ($j = $i + 1; $j -lt [Math]::Min($i + 6, $wf.Lines.Count); $j++) {
          if ($wf.Lines[$j] -match "versionSpec:\s*'?([^'\s]+)'?") { $spec = $Matches[1]; break }
        }
        [pscustomobject]@{ Where = "$($wf.Name):$($i + 1)"; Ref = $ref; Comment = $comment; VersionSpec = $spec }
      }
    })

  # Each line that runs the GitVersion tool.
  $script:Invocations = @(foreach ($wf in $Workflows) {
      for ($i = 0; $i -lt $wf.Lines.Count; $i++) {
        if ($wf.Lines[$i] -match '^\s*dotnet-gitversion(\s|$)') {
          [pscustomobject]@{ Where = "$($wf.Name):$($i + 1)"; Line = $wf.Lines[$i].Trim() }
        }
      }
    })

  # The GitVersion tool line each setup action major installs (the action's own versionSpec range).
  $script:ToolLineForActionMajor = @{ 'v5' = '7.0.x' }
}

Describe 'GitVersion tooling' {
  It 'installs GitVersion in every workflow that computes a version' {
    ($SetupSteps.Where | ForEach-Object { ($_ -split ':')[0] } | Sort-Object -Unique) |
      Should -Be @('release.yml', 'reusable-version.yml', 'start-release.yml')
  }

  It 'pins the setup action to a full commit sha with its version as the comment' {
    $bad = @($SetupSteps | Where-Object { $_.Ref -notmatch '^[0-9a-f]{40}$' -or $_.Comment -notmatch '^v\d+\.\d+\.\d+$' } |
        ForEach-Object { "$($_.Where): $($_.Ref) # $($_.Comment)" })
    $bad | Should -BeNullOrEmpty
  }

  It 'uses one setup action version everywhere' {
    @($SetupSteps | ForEach-Object { "$($_.Ref) # $($_.Comment)" } | Sort-Object -Unique).Count | Should -Be 1
  }

  It 'asks each setup action for the GitVersion line its major installs' {
    $bad = @($SetupSteps | Where-Object {
        $major = ($_.Comment -split '\.')[0]
        $_.VersionSpec -ne $ToolLineForActionMajor[$major]
      } | ForEach-Object { "$($_.Where): action $($_.Comment) with versionSpec '$($_.VersionSpec)'" })
    $bad | Should -BeNullOrEmpty
  }

  It 'keeps GitVersion.yml in the GitVersion 7 layout: only calculation and output at the top level' {
    $top = @(Get-Content -LiteralPath (Join-Path $Root 'GitVersion.yml') |
        Where-Object { $_ -match '^([A-Za-z][A-Za-z0-9_-]*):' } | ForEach-Object { $Matches[1] })
    $top | Should -Contain 'calculation'
    @($top | Where-Object { $_ -notin @('calculation', 'output') }) | Should -BeNullOrEmpty
  }

  It 'runs the tool in each workflow that installs it' {
    ($Invocations.Where | ForEach-Object { ($_ -split ':')[0] } | Sort-Object -Unique) |
      Should -Be @('release.yml', 'reusable-version.yml', 'start-release.yml')
  }

  It 'passes only POSIX arguments, which GitVersion 7 requires' {
    $bad = @($Invocations | Where-Object { $_.Line -match '\s/[A-Za-z]' -or $_.Line -match '\s-[A-Za-z]{2,}' } |
        ForEach-Object { "$($_.Where): $($_.Line)" })
    $bad | Should -BeNullOrEmpty
  }

  It 'passes the repository config and turns usage telemetry off' {
    $bad = @($Invocations | Where-Object { $_.Line -notmatch '--config GitVersion\.yml(\s|$)' -or $_.Line -notmatch '--telemetry-opt-out' } |
        ForEach-Object { "$($_.Where): $($_.Line)" })
    $bad | Should -BeNullOrEmpty
  }

  It 'reads no output variable GitVersion 7 renamed or removed' {
    $bad = @(foreach ($wf in $Workflows) {
        for ($i = 0; $i -lt $wf.Lines.Count; $i++) {
          # A JSON path (jq '.PreReleaseTag', or a helper's .PreReleaseTag argument). Case-sensitive, so the
          # workflows' own lower-camel output names (outputs.preReleaseTag) are not mistaken for one.
          if ($wf.Lines[$i] -cmatch '(?<![\w.])\.(PreReleaseTag|PreReleaseTagWithDash|CommitsSinceVersionSource)\b') {
            "$($wf.Name):$($i + 1): $($wf.Lines[$i].Trim())"
          }
        }
      })
    $bad | Should -BeNullOrEmpty
  }

  It 'reads the prerelease label name, not the full label, where it needs the name' {
    # The cut passes the label NAME (alpha) to the rollup: under GitVersion 7 that is PreReleaseLabelName;
    # PreReleaseLabel is now the full label (alpha.674) and would make the rollup key 'alpha.674'.
    $start = ($Workflows | Where-Object Name -EQ 'start-release.yml').Lines -join "`n"
    $start | Should -Match "PRE_LABEL=\`$\(jq -r '\.PreReleaseLabelName // `"`"'"
  }

  It 'reads the full prerelease label where it builds the prerelease suffix' {
    $version = ($Workflows | Where-Object Name -EQ 'reusable-version.yml').Lines -join "`n"
    $version | Should -Match "PRERELEASE=\`$\(jq -r '\.PreReleaseLabel'"
  }
}

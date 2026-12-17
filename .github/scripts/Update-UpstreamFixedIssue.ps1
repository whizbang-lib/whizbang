#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Opens one issue, labeled upstream-fixed, for each upstream defect Whizbang works around that is now fixed upstream.

.DESCRIPTION
    Reads .github/upstream-workarounds.txt (format and rules in its header; Test-UpstreamWorkarounds.ps1 keeps it in
    step with the code) and asks the GitHub API about each reference once, through Invoke-GhApi.ps1, which retries a
    transient failure:

      an issue closed as completed (state_reason completed)   fixed
      a pull request merged (merged_at set)                    fixed
      anything else (open, closed as not planned or as a duplicate, a pull request closed without merging)   not fixed

    For a fixed reference it keeps one issue: found among the issues carrying -Label, open or closed, by the marker
    "<!-- upstream-fixed: owner/repo#number -->" in its body or by its exact title "Upstream fix: owner/repo#number".

      none          opens it (creating the label from .github/labels.txt first), naming every listed path and what to
                    remove there;
      open          rewrites its body when the list changed, and otherwise leaves it alone;
      closed        leaves it closed and opens nothing: a maintainer closed it (the fix is not in a release Whizbang
                    can take yet, or the workaround went), so the check never opens a duplicate; unless upstream
                    reopened and closed again after the newest such issue was opened, which is a new fix and opens
                    a new issue.

    The upstream reference appears in the body only in code spans, so the issue adds no cross-reference to the upstream
    issue's timeline.

    A failed API call, an answer that is not an issue, a failed issue write or a list line that does not parse is
    printed as an ::error:: and fails the run (exit 1) after every other reference has been handled. A failure is never
    read as "still open".

    Needs GH_TOKEN with issues: write (any token reads the public upstream repositories).

.PARAMETER Repository
    owner/name of the repository the issues go to. Defaults to GITHUB_REPOSITORY.

.PARAMETER List
    The workaround list. Default: .github/upstream-workarounds.txt.

.PARAMETER Label
    The label the issues carry. Default: upstream-fixed. It must be defined in .github/labels.txt.

.PARAMETER ReportOnly
    Ask upstream and print what would happen, but write no issue or label (a run on a branch other than develop).

.EXAMPLE
    pwsh .github/scripts/Update-UpstreamFixedIssue.ps1 -Repository whizbang-lib/whizbang -ReportOnly
#>

param(
  [Parameter()]
  [string]$Repository = $env:GITHUB_REPOSITORY,

  [Parameter()]
  [string]$List = (Join-Path $PSScriptRoot '..' 'upstream-workarounds.txt'),

  [Parameter()]
  [string]$Label = 'upstream-fixed',

  [Parameter()]
  [switch]$ReportOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The list's parser, shared with the check that keeps the list and the code in step. Dot-sourcing sets that script's
# parameters (Root, ListPath) in this scope, so this script takes neither name.
. (Join-Path $PSScriptRoot 'Test-UpstreamWorkarounds.ps1')

$script:LabelsPath = Join-Path -Path $PSScriptRoot -ChildPath '..' -AdditionalChildPath 'labels.txt'
$script:GhApiScript = Join-Path $PSScriptRoot 'Invoke-GhApi.ps1'

function Invoke-Gh {
  <# .SYNOPSIS Runs gh with the given arguments and returns its output; throws when it fails. #>
  $out = & gh @args 2>&1
  if ($LASTEXITCODE -ne 0) { throw "gh $($args[0]) $($args[1]) failed (exit $LASTEXITCODE): $($out -join ' ')" }
  return ($out -join "`n")
}

function Invoke-UpstreamApi {
  <# .SYNOPSIS One GET of the GitHub API through Invoke-GhApi.ps1 (retried when transient); throws when it fails. #>
  param([Parameter(Mandatory)][string]$Endpoint)
  $errors = [IO.Path]::GetTempFileName()
  try {
    $out = & pwsh -NoProfile -File $script:GhApiScript $Endpoint 2>$errors
    if ($LASTEXITCODE -ne 0) {
      throw "gh api $Endpoint failed (exit $LASTEXITCODE): $((Get-Content -Raw -LiteralPath $errors).Trim())"
    }
    return ($out -join "`n")
  } finally {
    Remove-Item -LiteralPath $errors -ErrorAction SilentlyContinue
  }
}

function Get-LabelDefinition {
  <# .SYNOPSIS A label's color and description from .github/labels.txt (name | color | description). #>
  param([Parameter(Mandatory)][string]$Name)
  foreach ($line in Get-Content -LiteralPath $script:LabelsPath) {
    if ($line.StartsWith('#')) { continue }
    $parts = @($line -split '\|' | ForEach-Object { $_.Trim() })
    if ($parts.Count -eq 3 -and $parts[0] -eq $Name) {
      return [pscustomobject]@{ Name = $parts[0]; Color = $parts[1]; Description = $parts[2] }
    }
  }
  throw "Label '$Name' is not defined in .github/labels.txt."
}

function Format-UpstreamDate {
  <# .SYNOPSIS The date part of an API timestamp. #>
  param([AllowNull()][object]$Value)
  if ($Value -is [datetime]) { return $Value.ToUniversalTime().ToString('yyyy-MM-dd') }
  return ([string]$Value).Substring(0, [Math]::Min(10, ([string]$Value).Length))
}

function ConvertTo-UpstreamStatus {
  <# .SYNOPSIS Reads the issues endpoint's answer: Reference, Kind, Fixed, Title, Url, Resolution. Throws on anything else. #>
  param([Parameter(Mandatory)][string]$Reference, [Parameter(Mandatory)][AllowEmptyString()][string]$Json)
  try { $issue = $Json | ConvertFrom-Json } catch { throw "$Reference`: the API answer is not JSON: $($_.Exception.Message)" }
  $state = if ($issue -and $issue.PSObject.Properties['state']) { $issue.state } else { $null }
  if ($state -notin @('open', 'closed')) { throw "$Reference`: the API answer is not an issue or pull request (state '$state')." }
  $pull = if ($issue.PSObject.Properties['pull_request']) { $issue.pull_request } else { $null }
  if ($pull) {
    $merged = if ($pull.PSObject.Properties['merged_at']) { $pull.merged_at } else { $null }
    $kind = 'pull request'
    $fixed = [bool]$merged
    $fixedAt = $merged
    $resolution = if ($merged) { "merged on $(Format-UpstreamDate $merged)" } elseif ($state -eq 'closed') { 'closed without merging' } else { 'open' }
  } else {
    $reason = if ($issue.PSObject.Properties['state_reason']) { $issue.state_reason } else { $null }
    $kind = 'issue'
    $fixed = $state -eq 'closed' -and $reason -eq 'completed'
    $fixedAt = if ($fixed) { $issue.closed_at } else { $null }
    $resolution = if ($state -eq 'open') { 'open' } else {
      $how = if ($reason) { "closed as $($reason -replace '_', ' ')" } else { 'closed' }
      $milestone = if ($issue.PSObject.Properties['milestone'] -and $issue.milestone) { " (milestone $($issue.milestone.title))" } else { '' }
      "$how on $(Format-UpstreamDate $issue.closed_at)$milestone"
    }
  }
  [pscustomobject]@{
    Reference  = $Reference
    Kind       = $kind
    Fixed      = $fixed
    Title      = [string]$issue.title
    Url        = [string]$issue.html_url
    Resolution = $resolution
    FixedAt    = if ($fixedAt) { [datetimeoffset]$fixedAt } else { $null }
  }
}

function Get-UpstreamStatus {
  <# .SYNOPSIS Asks the API about one owner/repo#number; the issues endpoint answers for pull requests too. #>
  param([Parameter(Mandatory)][string]$Reference)
  $repo, $number = $Reference -split '#', 2
  ConvertTo-UpstreamStatus -Reference $Reference -Json (Invoke-UpstreamApi -Endpoint "repos/$repo/issues/$number")
}

function Get-UpstreamFixedIssueMarker {
  <# .SYNOPSIS The hidden line that identifies a reference's issue. #>
  param([Parameter(Mandatory)][string]$Reference)
  "<!-- upstream-fixed: $Reference -->"
}

function Format-UpstreamFixedIssueBody {
  <# .SYNOPSIS The issue body: how upstream resolved it, every path and what to remove, and what to check first. #>
  param([Parameter(Mandatory)][object]$Status, [Parameter(Mandatory)][object[]]$Entries)
  # A code span cannot hold a backtick, and outside one an @name would notify someone.
  $title = ($Status.Title -replace '`', "'" -replace '\s+', ' ').Trim()
  $rows = $Entries | ForEach-Object { "| ``$($_.Path)`` | $($_.Remove) |" }
  return (@(
      Get-UpstreamFixedIssueMarker -Reference $Status.Reference
      "The upstream $($Status.Kind) ``$($Status.Reference)`` was $($Status.Resolution): ``$title`` (``$($Status.Url)``)."
      ''
      'Whizbang works around it here (`.github/upstream-workarounds.txt`):'
      ''
      '| Path | What to remove |'
      '| --- | --- |'
      $rows
      ''
      '**Before removing anything**, check that a release Whizbang can take carries the fix: an upstream fix often ships only in a later version. Then remove the workaround, its `upstream-workaround:` markers and its lines in `.github/upstream-workarounds.txt` in one pull request (`Test-UpstreamWorkarounds.ps1` checks that they agree).'
      ''
      'If the fix cannot be taken yet, say why and close this issue: the weekly check never reopens or duplicates a closed one. While it is open, the check rewrites it when the list changes (`upstream-workarounds.yml`).'
    ) -join "`n")
}

function Update-UpstreamFixedIssue {
  <# .SYNOPSIS Opens, rewrites or leaves alone the one issue for a fixed reference; returns what it did. #>
  param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Reference,
    [Parameter(Mandatory)][string]$Body,
    [string]$Label = 'upstream-fixed',
    [Nullable[datetimeoffset]]$FixedAt = $null
  )
  $title = "Upstream fix: $Reference"
  $marker = Get-UpstreamFixedIssueMarker -Reference $Reference
  $listed = Invoke-Gh issue list -R $Repository --state all --label $Label --limit 1000 --json 'number,state,title,body,createdAt'
  $issues = @(if ($listed) { @($listed | ConvertFrom-Json) | Where-Object { $_ } })
  $mine = @($issues | Where-Object { $_.title -eq $title -or ($_.body -split "`r?`n") -contains $marker })
  $open = @($mine | Where-Object { $_.state -eq 'OPEN' })
  if ($open.Count -gt 0) {
    $number = $open[0].number
    if ($open[0].body -eq $Body) { return "unchanged #$number" }
    [void](Invoke-Gh issue edit $number -R $Repository --body $Body)
    return "updated #$number"
  }
  $outcome = 'opened'
  if ($mine.Count -gt 0) {
    # A closed issue was a maintainer's decision about the fix it was opened for. Only a later fix, upstream reopening
    # and closing again after the newest of them was opened, gets a new one.
    if ($null -eq $FixedAt) { return "closed #$($mine[0].number) left alone" }
    $newest = @($mine | Sort-Object -Property { [datetimeoffset]$_.createdAt } -Descending)[0]
    if ($FixedAt -le [datetimeoffset]$newest.createdAt) { return "closed #$($newest.number) left alone" }
    $outcome = "opened: upstream closed again after #$($newest.number) was opened"
  }
  $definition = Get-LabelDefinition -Name $Label
  [void](Invoke-Gh label create $definition.Name -R $Repository --color $definition.Color --description $definition.Description --force)
  [void](Invoke-Gh issue create -R $Repository --title $title --label $Label --body $Body)
  return $outcome
}

function Invoke-UpstreamWorkaroundCheck {
  <# .SYNOPSIS Handles every reference in the list once: Reference, Outcome, Failed for each. #>
  param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Entries,
    [string]$Label = 'upstream-fixed',
    [switch]$ReportOnly
  )
  foreach ($bad in @($Entries | Where-Object { -not $_.Reference })) {
    [pscustomobject]@{ Reference = '.github/upstream-workarounds.txt'; Outcome = "line $($bad.Line) cannot be read (run Test-UpstreamWorkarounds.ps1)."; Failed = $true }
  }
  $groups = @($Entries | Where-Object { $_.Reference } | Group-Object -Property { $_.Reference.ToLowerInvariant() })
  foreach ($group in $groups) {
    $reference = $group.Group[0].Reference
    try {
      $status = Get-UpstreamStatus -Reference $reference
      if (-not $status.Fixed) {
        [pscustomobject]@{ Reference = $reference; Outcome = "not fixed ($($status.Resolution))"; Failed = $false }
        continue
      }
      $done = if ($ReportOnly) { 'report only, no issue written' } else {
        $body = Format-UpstreamFixedIssueBody -Status $status -Entries $group.Group
        Update-UpstreamFixedIssue -Repository $Repository -Reference $reference -Body $body -Label $Label -FixedAt $status.FixedAt
      }
      [pscustomobject]@{ Reference = $reference; Outcome = "fixed upstream ($($status.Resolution)): $done"; Failed = $false }
    } catch {
      [pscustomobject]@{ Reference = $reference; Outcome = $_.Exception.Message; Failed = $true }
    }
  }
}

# Dot-sourcing for tests loads the functions without running anything.
if ($MyInvocation.InvocationName -eq '.') { return }

if (-not $Repository) { throw 'Set -Repository (owner/name) or GITHUB_REPOSITORY.' }
$entries = @(Read-UpstreamWorkaroundList -Text (Get-Content -Raw -LiteralPath $List))
$results = @(Invoke-UpstreamWorkaroundCheck -Repository $Repository -Entries $entries -Label $Label -ReportOnly:$ReportOnly)
foreach ($result in $results) {
  if ($result.Failed) { Write-Output "::error::$($result.Reference): $($result.Outcome)" }
  else { Write-Output "$($result.Reference): $($result.Outcome)" }
}
if (@($results | Where-Object Failed).Count -gt 0) { exit 1 }
exit 0

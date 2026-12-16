#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Keeps one GitHub issue open, labeled ci-nightly, while a nightly check fails, and closes it when the check passes.

.DESCRIPTION
    A nightly workflow runs with nobody watching, so a failure has to arrive somewhere a maintainer looks. This keeps
    one issue per check, found by its exact title among the open issues carrying -Label:

      failure   opens the issue (creating the label from .github/labels.txt first), or rewrites the open one's body
                with the latest run's link and report;
      success   closes the open issue with a comment linking the passing run;
      anything else (canceled, skipped) changes nothing: such a run says nothing about the check.

    The same shape as the settings-drift issue (Test-SettingsDrift.ps1). Used by samples-aot.yml, whose report is the
    samples table Publish-SamplesAot.ps1 writes.

    Needs GH_TOKEN with issues: write.

.PARAMETER Repository
    owner/name. Defaults to GITHUB_REPOSITORY.

.PARAMETER Title
    The issue's title, which identifies it.

.PARAMETER Outcome
    The check's job result: failure, success, or anything else to do nothing.

.PARAMETER Label
    The label the issue carries. Default: ci-nightly. It must be defined in .github/labels.txt.

.PARAMETER Workflow
    The check's name, for the issue body.

.PARAMETER RunUrl
    The run to link.

.PARAMETER ReportPath
    A markdown file to put in the issue body; a missing file is reported as such.

.PARAMETER Resolution
    What a reader should do, for the issue body.

.EXAMPLE
    pwsh .github/scripts/Update-NightlyFailureIssue.ps1 -Title 'Nightly: samples fail' -Outcome failure -ReportPath summary.md
#>

param(
    [Parameter()]
    [string]$Repository = $env:GITHUB_REPOSITORY,

    [Parameter(Mandatory)]
    [string]$Title,

    [Parameter(Mandatory)]
    [AllowEmptyString()]
    [string]$Outcome,

    [Parameter()]
    [string]$Label = 'ci-nightly',

    [Parameter()]
    [string]$Workflow = 'A nightly check',

    [Parameter()]
    [string]$RunUrl = '',

    [Parameter()]
    [string]$ReportPath = '',

    [Parameter()]
    [string]$Resolution = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:LabelsPath = Join-Path -Path $PSScriptRoot -ChildPath '..' -AdditionalChildPath 'labels.txt'
# GitHub refuses an issue body over 65,536 characters; the report is cut to leave room for the rest.
$script:MaxReportLength = 60000

function Invoke-Gh {
  <# .SYNOPSIS Runs gh with the given arguments and returns its output; throws when it fails. #>
  $out = & gh @args 2>&1
  if ($LASTEXITCODE -ne 0) { throw "gh $($args[0]) $($args[1]) failed (exit $LASTEXITCODE): $($out -join ' ')" }
  return ($out -join "`n")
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

function Format-NightlyIssueBody {
  <# .SYNOPSIS The issue body: which check failed, the run, its report, and how to resolve it. #>
  param([string]$Workflow, [string]$RunUrl, [AllowEmptyString()][string]$Report, [string]$Resolution = '')
  $text = if (-not $Report) {
    'The run wrote no report: it failed before the check produced one. Its log says why.'
  } elseif ($Report.Length -gt $script:MaxReportLength) {
    $Report.Substring(0, $script:MaxReportLength) + "`n`n_(report cut at $($script:MaxReportLength) characters; the run has all of it)_"
  } else { $Report }
  return @(
    "**$Workflow** failed on its nightly run against ``develop``: [run]($RunUrl), $((Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm')) UTC."
    ''
    $text
    ''
    $(if ($Resolution) { "**To resolve:** $Resolution" } else { '**To resolve:** fix the cause the report names.' })
    ''
    'Every failing nightly run rewrites this issue with its own run and report; it closes itself on the first nightly run that passes.'
  ) -join "`n"
}

function Update-NightlyFailureIssue {
  <# .SYNOPSIS Opens or rewrites the one issue on a failure; closes it on a pass; leaves it alone otherwise. #>
  param(
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$Title,
    [Parameter(Mandatory)][AllowEmptyString()][string]$Outcome,
    [string]$Label = 'ci-nightly',
    [string]$Body = '',
    [string]$RunUrl = ''
  )
  if ($Outcome -notin @('failure', 'success')) { return }
  $listed = Invoke-Gh issue list -R $Repository --state open --label $Label --search "`"$Title`" in:title" --json 'number,title'
  $open = @(if ($listed) { @($listed | ConvertFrom-Json) | Where-Object { $_ -and $_.title -eq $Title } })
  $number = if ($open.Count -gt 0) { $open[0].number } else { $null }
  if ($Outcome -eq 'success') {
    if ($number) { [void](Invoke-Gh issue close $number -R $Repository --comment "The nightly run passes again ([run]($RunUrl)).") }
    return
  }
  if ($number) {
    [void](Invoke-Gh issue edit $number -R $Repository --body $Body)
    return
  }
  $definition = Get-LabelDefinition -Name $Label
  [void](Invoke-Gh label create $definition.Name -R $Repository --color $definition.Color --description $definition.Description --force)
  [void](Invoke-Gh issue create -R $Repository --title $Title --label $Label --body $Body)
}

# Dot-sourcing for tests loads the functions without running anything.
if ($MyInvocation.InvocationName -eq '.') { return }

if (-not $Repository) { throw 'Set -Repository (owner/name) or GITHUB_REPOSITORY.' }
$report = if ($ReportPath -and (Test-Path -LiteralPath $ReportPath)) { Get-Content -Raw -LiteralPath $ReportPath } else { '' }
$body = Format-NightlyIssueBody -Workflow $Workflow -RunUrl $RunUrl -Report $report -Resolution $Resolution
Update-NightlyFailureIssue -Repository $Repository -Title $Title -Label $Label -Outcome $Outcome -Body $body -RunUrl $RunUrl
Write-Output "Nightly issue '$Title': $Outcome handled."

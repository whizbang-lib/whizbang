#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Fails when a native AOT publish reports a trim or AOT warning its baseline does not list, or no longer reports one
    the baseline lists.

.DESCRIPTION
    The native AOT GraphQL host (tests/Whizbang.NativeAot.GraphQL.Tests, #3142) is published with HotChocolate 16, which
    is not yet clean under native AOT: the native compiler reports trim (IL2xxx) and AOT (IL3xxx) warnings for its
    assemblies, once per assembly (TrimmerSingleWarn). The publish cannot fail on them, so this check holds the line
    instead: every warning the publish reports today is listed in the host's baseline, and

    - a warning the baseline does not list fails, whether it comes from a HotChocolate update, a new HotChocolate
      assembly in the graph, or Whizbang or the host itself (which report each warning at its call site and must have
      none);
    - a baseline entry the publish no longer reports fails too, so the entry is deleted once HotChocolate fixes the path
      and the list only shrinks.

    A warning is compared by its code and its text, with what changes from one machine to another removed: the file
    and line it was reported at, the project in brackets and the help link. Every failure is printed, as a GitHub
    error annotation.

    Run by the Test · Native AOT GraphQL job in .github/workflows/ci.yml on the publish's MSBuild log. Exit 0 on pass,
    1 on fail.

.PARAMETER Log
    The publish's MSBuild log (dotnet publish -fileLoggerParameters:LogFile=...). A missing file fails.

.PARAMETER Baseline
    The baseline: one warning per line, as "ILnnnn: text"; blank lines and lines starting with # are skipped.

.EXAMPLE
    pwsh .github/scripts/Test-NativeAotWarningBaseline.ps1 -Log artifacts/publish.log -Baseline tests/Whizbang.NativeAot.GraphQL.Tests/native-aot-warnings.txt
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)]
  [string]$Log,

  [Parameter(Mandatory)]
  [string]$Baseline
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# "<origin>: [subcategory] warning|error ILnnnn: <text>", as MSBuild prints a canonical diagnostic. Only trim (IL2xxx)
# and AOT and single-file (IL3xxx) codes are read.
$script:IlWarningPattern = '\b(?:warning|error)\s+(?<code>IL[23]\d{3})\s*:\s*(?<text>.*)$'

function ConvertTo-IlWarningKey {
  <# .SYNOPSIS The warning on one log line as "ILnnnn: text", with no path, project or help link; $null for any other line. #>
  param([Parameter(Mandatory)][AllowEmptyString()][string]$Line)
  $match = [regex]::Match($Line, $script:IlWarningPattern)
  if (-not $match.Success) { return $null }
  $text = $match.Groups['text'].Value -replace '\s+\[[^\]]*\]\s*$', ''
  $text = $text -replace '\s*For more information see https?://\S+', ''
  return "$($match.Groups['code'].Value): $($text.Trim())"
}

function Get-PublishIlWarning {
  <# .SYNOPSIS Every distinct trim and AOT warning in a publish log, sorted. #>
  param([Parameter(Mandatory)][string]$Path)
  $keys = foreach ($line in Get-Content -LiteralPath $Path) {
    $key = ConvertTo-IlWarningKey -Line $line
    if ($key) { $key }
  }
  return @($keys | Sort-Object -Unique -CaseSensitive)
}

function Read-WarningBaseline {
  <# .SYNOPSIS The baseline's entries, trimmed, without comments and blank lines. #>
  param([Parameter(Mandatory)][string]$Path)
  return @(Get-Content -LiteralPath $Path | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
}

function Compare-WarningBaseline {
  <# .SYNOPSIS The warnings the baseline does not list (New) and the entries no warning matches (Stale). #>
  param(
    [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Warning,
    [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Baseline
  )
  $listed = [System.Collections.Generic.HashSet[string]]::new([string[]]$Baseline, [System.StringComparer]::Ordinal)
  $reported = [System.Collections.Generic.HashSet[string]]::new([string[]]$Warning, [System.StringComparer]::Ordinal)
  return [pscustomobject]@{
    New   = @($Warning | Where-Object { -not $listed.Contains($_) })
    Stale = @($Baseline | Where-Object { -not $reported.Contains($_) })
  }
}

# Dot-sourcing for tests loads the functions without running the check.
if ($MyInvocation.InvocationName -eq '.') { return }

if (-not (Test-Path -LiteralPath $Log -PathType Leaf)) {
  Write-Output "::error::There is no publish log at $Log, so the native AOT warnings cannot be checked."
  exit 1
}

$warnings = @(Get-PublishIlWarning -Path $Log)
$comparison = Compare-WarningBaseline -Warning $warnings -Baseline @(Read-WarningBaseline -Path $Baseline)
foreach ($warning in $comparison.New) { Write-Output "::error::New native AOT warning: $warning" }
foreach ($entry in $comparison.Stale) { Write-Output "::error::Baselined warning no longer reported (delete the entry): $entry" }
if ($comparison.New.Count -gt 0 -or $comparison.Stale.Count -gt 0) {
  Write-Output "$($comparison.New.Count) new warning(s) and $($comparison.Stale.Count) stale baseline entr(y/ies) against $Baseline."
  Write-Output 'A new warning is a reflection or run-time code path the native binary may not run: fix it, or, for an upstream assembly, add it to the baseline with the reason. A stale entry is a path that was fixed: delete it.'
  exit 1
}
Write-Output "$($warnings.Count) warning$(if ($warnings.Count -ne 1) { 's' }), all baselined in $Baseline."
exit 0

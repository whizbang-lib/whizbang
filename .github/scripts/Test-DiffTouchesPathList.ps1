#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Tells whether any file that differs between two commits matches a path list.

.DESCRIPTION
    Lists the files that differ from -Base to -Head through the GitHub compare API and matches each against the globs
    in -List (the syntax of .github/inert-paths.txt: `**` crosses directories, `*` does not, # starts a comment).
    Exit 0 when a differing file matches, or when the difference cannot be established (a failed lookup, or a diff
    too large for the compare API to list in full): the answer fails toward "touched", so a job gated on it runs
    rather than being skipped on a change nobody classified. Exit 1 when no differing file matches. Prints the
    verdict and the matching files.

    Used by ci.yml (the "Detect changes" plan job) with .github/native-aot-paths.txt, to run Test - Native AOT only
    when a change reaches the native AOT host (#3121). -Base must be an ancestor of -Head, as for Test-InertDiff.ps1.

    Needs GH_TOKEN and REPO in the environment.

.PARAMETER Base
    The earlier commit.

.PARAMETER Head
    The later commit.

.PARAMETER List
    The path list to match against.

.EXAMPLE
    pwsh .github/scripts/Test-DiffTouchesPathList.ps1 -Base 0a5497b6a -Head 975a88f61 -List .github/native-aot-paths.txt
#>

param(
    [Parameter(Mandatory)]
    [string]$Base,

    [Parameter(Mandatory)]
    [string]$Head,

    [Parameter(Mandatory)]
    [string]$List
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# ConvertTo-GlobRegex, shared with the inert list so the two lists read the same syntax.
. (Join-Path -Path $PSScriptRoot -ChildPath 'Test-InertDiff.ps1') -Base $Base -Head $Head

function Get-PathListPattern {
  <# .SYNOPSIS The globs of a path list, compiled; blank lines and # comments are skipped. #>
  param([Parameter(Mandatory)][string]$Path)
  return @(Get-Content -LiteralPath $Path | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') } |
    ForEach-Object { ConvertTo-GlobRegex $_ })
}

function Select-PathListMatch {
  <# .SYNOPSIS The files that any of the patterns matches. #>
  param([AllowEmptyCollection()][string[]]$File, [regex[]]$Pattern)
  foreach ($f in $File) {
    if ($Pattern | Where-Object { $_.IsMatch($f) }) { $f }
  }
}

function Invoke-CompareApi {
  <# .SYNOPSIS The compare API's JSON for Base...Head, or nothing when the call fails. #>
  param([string]$Base, [string]$Head)
  $json = gh api "repos/$env:REPO/compare/$Base...$Head" 2>$null
  if ($LASTEXITCODE -ne 0) { return $null }
  return $json
}

function Get-DiffFile {
  <# .SYNOPSIS The files that differ from Base to Head; $null when the difference cannot be established. #>
  param([string]$Base, [string]$Head)
  $json = Invoke-CompareApi -Base $Base -Head $Head
  if (-not $json) { return $null }
  $files = @(($json | ConvertFrom-Json).files | ForEach-Object { $_.filename })
  return , $files
}

function Test-DiffTouchesPathList {
  <# .SYNOPSIS Whether the change from Base to Head touches the list, and why. #>
  param([string]$Base, [string]$Head, [string]$List)
  $files = Get-DiffFile -Base $Base -Head $Head
  if ($null -eq $files) { return [pscustomobject]@{ Touched = $true; Reason = "touched: cannot compare $Base...$Head" } }
  $files = @($files)
  if ($files.Count -ge 300) { return [pscustomobject]@{ Touched = $true; Reason = 'touched: 300+ files differ, too many to classify' } }
  $matched = @(Select-PathListMatch -File $files -Pattern (Get-PathListPattern -Path $List))
  if ($matched.Count -eq 0) { return [pscustomobject]@{ Touched = $false; Reason = "untouched: no differing file matches $List" } }
  $shown = ($matched | Select-Object -First 20) -join ', '
  return [pscustomobject]@{ Touched = $true; Reason = "touched: $shown$(if ($matched.Count -gt 20) { ' ...' })" }
}

# Dot-sourcing for tests loads the functions without calling the compare API.
if ($MyInvocation.InvocationName -eq '.') { return }

$verdict = Test-DiffTouchesPathList -Base $Base -Head $Head -List $List
Write-Output $verdict.Reason
exit ([int](-not $verdict.Touched))

#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Fails when .github/upstream-workarounds.txt and the upstream-workaround markers in the code disagree.

.DESCRIPTION
    Code that works around a defect in a dependency (an EF Core, HotChocolate or Dapper.AOT issue) is listed in
    .github/upstream-workarounds.txt, one line per path: "<owner/repo#number> | <path> | <what to remove>". The code
    itself carries a comment with the marker "upstream-workaround:" followed by the same reference, in its file type's
    comment syntax. The weekly upstream check (upstream-workarounds.yml, Update-UpstreamFixedIssue.ps1) reads the list
    and opens an issue when the upstream issue is closed as completed or the pull request is merged.

    The list is only as good as its agreement with the code, so this fails on:

    - a line that is not three fields, a reference of the form owner/repo#number, a repository-relative path with
      forward slashes that stays inside the repository, and a non-empty description;
    - one reference and path listed twice;
    - a listed path that no longer exists;
    - a listed reference with no marker in any tracked file under its path (a file, or a directory and everything
      under it);
    - a marker in a tracked file whose reference is not listed, or is listed only for paths that do not cover the file.

    Markers are read from tracked text files with git grep, so an untracked scratch file never fails it. The list
    itself is not read for markers.

    Run by the "Test · Pipeline scripts" job through its Pester test. Exit 0 on pass, 1 on fail.

.PARAMETER Root
    The repository root. Defaults to two levels above this script.

.PARAMETER ListPath
    The list, relative to the root. Default: .github/upstream-workarounds.txt.
#>
[CmdletBinding()]
param(
  [string]$Root = (Join-Path $PSScriptRoot '..' '..'),
  [string]$ListPath = '.github/upstream-workarounds.txt'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:Keyword = 'upstream-workaround:'
$script:ReferencePattern = '[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+#[1-9][0-9]*'
$script:MarkerPattern = [regex]::Escape($script:Keyword) + '[ \t]*(?<ref>' + $script:ReferencePattern + ')'
$script:ListName = '.github/upstream-workarounds.txt'

function Test-UpstreamWorkaroundPath {
  <# .SYNOPSIS Whether a listed path is repository-relative, uses forward slashes and stays inside the repository. #>
  param([AllowEmptyString()][string]$Path)
  if (-not $Path -or $Path.StartsWith('/') -or $Path.Contains('\')) { return $false }
  return -not (@($Path -split '/') -contains '..')
}

function Read-UpstreamWorkaroundList {
  <#
  .SYNOPSIS Lines of the list: Reference, Path, Remove, Line. "#" starts a comment line.
  .DESCRIPTION A line that does not parse comes back with no Reference, so the check names it.
  #>
  param([Parameter(Mandatory)][AllowEmptyString()][string]$Text)
  $lines = $Text -split "`r?`n"
  for ($i = 0; $i -lt $lines.Count; $i++) {
    $line = $lines[$i].Trim()
    if ($line -eq '' -or $line.StartsWith('#')) { continue }
    $fields = @($line -split '\|' | ForEach-Object { $_.Trim() })
    $ok = $fields.Count -eq 3 -and $fields[0] -match "^$($script:ReferencePattern)$" -and
      (Test-UpstreamWorkaroundPath -Path $fields[1]) -and $fields[2] -ne ''
    [pscustomobject]@{
      Reference = if ($ok) { $fields[0] } else { $null }
      Path      = if ($ok) { $fields[1] } else { $null }
      Remove    = if ($ok) { $fields[2] } else { $null }
      Line      = $i + 1
    }
  }
}

function Get-UpstreamWorkaroundMarker {
  <# .SYNOPSIS Every marker in `git grep -n -z` output ("path NUL line NUL text"): Reference, Path, Line. #>
  param([Parameter(Mandatory)][AllowEmptyCollection()][AllowEmptyString()][string[]]$GrepOutput)
  foreach ($row in $GrepOutput) {
    $parts = @($row -split "`0", 3)
    if ($parts.Count -ne 3) { continue }
    foreach ($match in [regex]::Matches($parts[2], $script:MarkerPattern)) {
      [pscustomobject]@{ Reference = $match.Groups['ref'].Value; Path = $parts[0]; Line = [int]$parts[1] }
    }
  }
}

function Test-UnderPath {
  <# .SYNOPSIS Whether a file is the listed path, or under it when the path is a directory. #>
  param([Parameter(Mandatory)][string]$File, [Parameter(Mandatory)][string]$Path)
  $directory = $Path.TrimEnd('/')
  return $File -eq $directory -or $File.StartsWith("$directory/", [StringComparison]::Ordinal)
}

function Find-UpstreamWorkaroundProblem {
  <# .SYNOPSIS One message per disagreement between the list and the markers. #>
  param(
    [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Entries,
    [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Markers,
    [Parameter(Mandatory)][scriptblock]$PathExists
  )
  $seen = @{}
  $listed = @()
  foreach ($entry in $Entries) {
    if (-not $entry.Reference) {
      "$($script:ListName) line $($entry.Line) is not '<owner/repo#number> | <path> | <what to remove>' with a repository-relative path."
      continue
    }
    $key = "$($entry.Reference.ToLowerInvariant()) | $($entry.Path.TrimEnd('/'))"
    if ($seen.ContainsKey($key)) {
      "$($script:ListName) lists $($entry.Reference) for $($entry.Path) more than once (lines $($seen[$key]) and $($entry.Line))."
      continue
    }
    $seen[$key] = $entry.Line
    $listed += $entry
    if (-not (& $PathExists $entry.Path)) {
      "$($script:ListName) line $($entry.Line) lists $($entry.Path), which does not exist. Remove the line if the workaround went, or correct the path."
      continue
    }
    $marked = @($Markers | Where-Object { $_.Reference -eq $entry.Reference -and (Test-UnderPath -File $_.Path -Path $entry.Path) })
    if ($marked.Count -eq 0) {
      "$($script:ListName) line $($entry.Line): nothing under $($entry.Path) carries the marker '$($script:Keyword) $($entry.Reference)'. Mark the workaround's code, or correct the path."
    }
  }
  foreach ($marker in $Markers) {
    $paths = @($listed | Where-Object { $_.Reference -eq $marker.Reference })
    if ($paths.Count -eq 0) {
      "$($marker.Path):$($marker.Line) carries '$($script:Keyword) $($marker.Reference)', which $($script:ListName) does not list. Add a line for it, or remove the marker."
    } elseif (-not @($paths | Where-Object { Test-UnderPath -File $marker.Path -Path $_.Path })) {
      "$($marker.Path):$($marker.Line) carries '$($script:Keyword) $($marker.Reference)', but no path listed for $($marker.Reference) covers it. List the file, or remove the marker."
    }
  }
}

function Get-RepositoryUpstreamWorkaroundMarker {
  <# .SYNOPSIS Every marker in the repository's tracked text files, except the list. #>
  param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][string]$ListPath)
  $output = @(git -C $Root grep -n -z -I -F -e $script:Keyword -- . ":(exclude)$ListPath" 2>&1)
  # git grep exits 1 when nothing matches; anything above that is a failure, never "no markers".
  if ($LASTEXITCODE -gt 1) { throw "git grep failed (exit $LASTEXITCODE): $($output -join ' ')" }
  Get-UpstreamWorkaroundMarker -GrepOutput @($output | ForEach-Object { "$_" })
}

# Dot-sourcing for tests loads the functions without running the check.
if ($MyInvocation.InvocationName -eq '.') { return }

$entries = @(Read-UpstreamWorkaroundList -Text (Get-Content -Raw -LiteralPath (Join-Path $Root $ListPath)))
$markers = @(Get-RepositoryUpstreamWorkaroundMarker -Root $Root -ListPath $ListPath)
$exists = { param([string]$Path) Test-Path -LiteralPath (Join-Path $Root $Path) }
$problems = @(Find-UpstreamWorkaroundProblem -Entries $entries -Markers $markers -PathExists $exists)
if ($problems.Count -eq 0) {
  Write-Output "Every upstream workaround in $ListPath is marked in its code, and every marker is listed ($($entries.Count) lines, $($markers.Count) markers)."
  exit 0
}
$problems | ForEach-Object { Write-Output "::error::$_" }
Write-Output "Keep $ListPath and the '$($script:Keyword) owner/repo#number' comments in step: the weekly upstream check reads the list to say when a workaround can go."
exit 1

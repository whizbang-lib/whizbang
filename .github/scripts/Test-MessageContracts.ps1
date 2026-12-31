#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Fails when a message contract lock that was already on the shared branch is changed or removed.

.DESCRIPTION
    Whizbang's own messages reach services that run other versions of it, so each version of each message is
    recorded once and never changes (src/*/.whizbang/contracts). The build compares the messages with their
    locks; this compares the locks with the ones released, which only `whizbang contracts verify` can, because a
    lock changed together with its message builds.

    Building the CLI takes minutes, so it runs only when a lock file of the base was changed or removed. A new
    lock can't be wrong here: nothing was released under it.

.PARAMETER Base
    The commit the change starts from: a pull request's or queue entry's base, or what a push replaced. All zeros
    when there was none.

.PARAMETER SharedBranch
    The branch a version is released by reaching.

.PARAMETER Cli
    The CLI to run instead of this checkout's, for the tests.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)][string]$Base,
  [Parameter(Mandatory)][string]$SharedBranch,
  [string]$Cli
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$arguments = @('contracts', 'verify', '--no-build', '--shared-branch', $SharedBranch)
if ($Base -notmatch '^0+$') {
  git rev-parse --verify --quiet "$Base^{commit}" | Out-Null
  if ($LASTEXITCODE -ne 0) {
    Write-Output "::error::Commit $Base is not in this clone, so the message contract locks can't be compared with it. Check out the whole history (fetch-depth: 0)."
    exit 1
  }
  $changed = @(git diff --name-only --no-renames --diff-filter=DMT $Base HEAD -- ':(glob)**/.whizbang/contracts/*/v*.json')
  if ($LASTEXITCODE -ne 0) { throw 'git diff failed.' }
  if ($changed.Count -eq 0) {
    Write-Output 'No message contract lock was changed or removed.'
    exit 0
  }
  Write-Output "Changed or removed: $($changed -join ', ')"
  $arguments += @('--since', $Base)
}

if ($Cli) {
  & $Cli @arguments
} else {
  dotnet run --project (Join-Path $PSScriptRoot '..' '..' 'tools' 'Whizbang.CLI') -c Release --framework net11.0 -- @arguments
}
exit $LASTEXITCODE

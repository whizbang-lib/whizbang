#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

<#
.SYNOPSIS
    Bounds each attempt of .github/actions/download-artifact-retry, and says what each one did.

.DESCRIPTION
    An artifact download can stall with no error (#2784), and twice on one runner (#3431). The composite action downloads in
    up to four attempts, but GitHub gives a composite action's steps no timeout-minutes, so nothing would end a stalled
    attempt. This script does: before an attempt it starts a process that waits out the attempt's minutes and then ends the
    download, and the runner reports that step as failed and goes on to the next attempt.

    It ends only the download-artifact process started by the runner process that started this script, so a download of
    another job on the same machine is left alone. The attempt's token file is what keeps the wait alive: when the attempt
    is over, the next call removes the file, and the waiting process ends without touching anything.

    Without -Outcome: reports the attempt before this one, if there was one, and starts the limit of this one.
    With -Outcome: reports the last attempt that ran. A failure exits 1.

.EXAMPLE
    pwsh .github/scripts/Limit-ArtifactDownload.ps1 -Attempt 1 -Attempts 4 -Artifact build-123 -Minutes 3

.NOTES
    Tested by .github/scripts/tests/Limit-ArtifactDownload.Tests.ps1.
#>
[CmdletBinding()]
param(
  [int]$Attempt,
  [int]$Attempts,
  [string]$Artifact,
  [int]$Minutes,
  [ValidateSet('', 'success', 'failure')]
  [string]$Outcome = '',
  [string]$StateDirectory = (Join-Path ($env:RUNNER_TEMP ?? [System.IO.Path]::GetTempPath()) 'artifact-download-limit'),
  # The waiting process only: the token file, and the runner process whose download it ends.
  [string]$WaitToken,
  [int]$WorkerId
)

$ErrorActionPreference = 'Stop'

# Every process, with its parent and command line. Get-Process has no command line on macOS, so ps answers there.
function Get-RunningProcess {
  if ($IsWindows) {
    return Get-CimInstance Win32_Process | ForEach-Object {
      [pscustomobject]@{ Id = [int]$_.ProcessId; ParentId = [int]$_.ParentProcessId; CommandLine = $_.CommandLine }
    }
  }
  ps -A -ww -o 'pid=,ppid=,command=' | ForEach-Object {
    if ($_ -match '^\s*(\d+)\s+(\d+)\s+(.*)$') {
      [pscustomobject]@{ Id = [int]$Matches[1]; ParentId = [int]$Matches[2]; CommandLine = $Matches[3] }
    }
  }
}

# The download-artifact processes that $WorkerId started.
function Find-ArtifactDownload([object[]]$Processes, [int]$WorkerId) {
  $Processes | Where-Object { $_.ParentId -eq $WorkerId -and $_.CommandLine -match '[\\/]actions[\\/]download-artifact[\\/]' }
}

# Waits, then ends the download unless the attempt was over first.
function Wait-ArtifactDownloadLimit([string]$Token, [int]$WorkerId, [int]$Seconds) {
  Start-Sleep -Seconds $Seconds
  if (-not (Test-Path -LiteralPath $Token)) { return }
  $downloads = @(Find-ArtifactDownload -Processes (Get-RunningProcess) -WorkerId $WorkerId)
  if ($downloads.Count -eq 0) { return }
  # Before the process ends, so the step that reads it after the download failed always finds it.
  Set-Content -LiteralPath $Token -Value 'stopped'
  $downloads | ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
}

# What the attempt that just ended did, and the end of its limit.
function Complete-ArtifactDownloadAttempt([string]$StateDirectory, [int]$Minutes) {
  $stopped = $false
  foreach ($token in Get-ChildItem -LiteralPath $StateDirectory -Filter '*.limit' -ErrorAction SilentlyContinue) {
    $stopped = $stopped -or (Get-Content -LiteralPath $token.FullName) -eq 'stopped'
    Remove-Item -LiteralPath $token.FullName -Force
  }
  $stopped ? "was stopped after its $Minutes minutes: the transfer had stalled" : 'failed (see its log above)'
}

# Dot-sourced by the tests, which call the functions themselves.
if ($MyInvocation.InvocationName -eq '.') { return }

if ($WaitToken) {
  Wait-ArtifactDownloadLimit -Token $WaitToken -WorkerId $WorkerId -Seconds ($Minutes * 60)
  return
}

$ended = Complete-ArtifactDownloadAttempt -StateDirectory $StateDirectory -Minutes $Minutes
if ($Outcome -eq 'success') {
  "Downloaded '$Artifact' on attempt $Attempt of $Attempts."
  return
}
if ($Outcome -eq 'failure') {
  "::error::Could not download '$Artifact' in $Attempts attempts of at most $Minutes minutes each. The last attempt $ended. " +
  'Every attempt ran on this runner; run the failed job again to use another.'
  exit 1
}

if ($Attempt -gt 1) {
  "::warning::Attempt $($Attempt - 1) of $Attempts to download '$Artifact' $ended. Trying again."
}
"Attempt $Attempt of $Attempts to download '$Artifact', for at most $Minutes minutes."
New-Item -ItemType Directory -Path $StateDirectory -Force | Out-Null
$token = Join-Path $StateDirectory "$([guid]::NewGuid()).limit"
New-Item -ItemType File -Path $token | Out-Null
# Its output goes to files: a step does not end while a process it started still holds the step's own output.
$wait = @{
  FilePath               = (Get-Process -Id $PID).Path
  ArgumentList           = @('-NoProfile', '-File', "`"$PSCommandPath`"", '-WaitToken', "`"$token`"", '-WorkerId', (Get-Process -Id $PID).Parent.Id, '-Minutes', $Minutes)
  RedirectStandardOutput = "$token.out"
  RedirectStandardError  = "$token.err"
}
if ($IsWindows) { $wait.WindowStyle = 'Hidden' }
Start-Process @wait

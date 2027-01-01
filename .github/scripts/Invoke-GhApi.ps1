#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Runs `gh api` with the given arguments, retrying a transient GitHub failure with a bounded backoff.

.DESCRIPTION
    The post-merge and merge-queue gates read run, commit and artifact facts from the GitHub API. One
    transient 502 used to fail a gate, and the merge's alpha was never published (#2684). Every such call
    goes through this script instead of calling `gh api` directly.

    A transient failure is retried: an HTTP 5xx, or a network failure gh reports without a status (a reset
    or refused connection, a timeout, an unexpected EOF). Everything else is a result and comes back at
    once, unretried: a 4xx (the thing is not there, or the token may not read it), any other failure (a jq
    error), and a successful empty answer, which the caller decides about.

    Only the final attempt's output is passed on: its stdout byte for byte (an artifact zip redirected to a
    file stays intact), its stderr as text, and its exit code. A failed attempt's partial output is dropped.
    When every attempt failed transiently, an ::error:: names the endpoint and the last error.

    Arguments are passed to `gh api` verbatim: `Invoke-GhApi.ps1 repos/o/r/actions/runs/1 --jq .id` runs
    `gh api repos/o/r/actions/runs/1 --jq .id`. pwsh splits a `-flag:value` argument in two, so spell a
    flag's value as a separate argument.

    GH_API_ATTEMPTS sets the number of attempts (default 4) and GH_API_RETRY_DELAY_SECONDS the first delay
    (default 3), which doubles after each failed attempt: 3, 6 and 12 seconds by default. Exit code: gh's.

.EXAMPLE
    ART_ID=$(pwsh -NoProfile -File .github/scripts/Invoke-GhApi.ps1 "repos/$REPO/actions/runs/$RUN/artifacts" --jq '.artifacts[0].id')

.EXAMPLE
    pwsh -NoProfile -File .github/scripts/Invoke-GhApi.ps1 "repos/$REPO/actions/artifacts/$ART_ID/zip" > manifest.zip
#>

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# gh api flags that take a value, so the endpoint is not mistaken for one.
$script:GhApiValueFlags = @(
  '-X', '--method', '-H', '--header', '-f', '--raw-field', '-F', '--field', '-q', '--jq', '-t', '--template',
  '--input', '--hostname', '--cache', '-p', '--preview')

# The endpoint the arguments name: the first argument that is neither a flag nor a flag's value.
function Get-GhApiEndpoint {
  [OutputType([string])]
  param([Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Arguments)
  for ($i = 0; $i -lt $Arguments.Count; $i++) {
    $arg = $Arguments[$i]
    if ($script:GhApiValueFlags -contains $arg) { $i++; continue }
    if (-not $arg.StartsWith('-')) { return $arg }
  }
  return ($Arguments -join ' ')
}

# Whether a failed gh call's stderr describes a transient failure worth another attempt.
function Test-GhApiTransient {
  [OutputType([bool])]
  param([AllowEmptyString()][string]$ErrorText)
  if ($ErrorText -match '\(HTTP 4\d\d\)') { return $false }
  if ($ErrorText -match '\(HTTP 5\d\d\)') { return $true }
  return $ErrorText -match 'connection reset|connection refused|TLS handshake timeout|i/o timeout|Client\.Timeout|context deadline exceeded|unexpected EOF'
}

# One gh api call: its stdout in a temporary file (bytes, never decoded), its stderr as text, its exit code.
function Invoke-GhApiOnce {
  param([Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Arguments, [Parameter(Mandatory)][string]$OutFile)
  $psi = [Diagnostics.ProcessStartInfo]::new('gh')
  $psi.ArgumentList.Add('api')
  foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
  $psi.UseShellExecute = $false
  $psi.RedirectStandardOutput = $true
  $psi.RedirectStandardError = $true
  $process = [Diagnostics.Process]::Start($psi)
  $file = [IO.File]::Create($OutFile)
  try {
    $copy = $process.StandardOutput.BaseStream.CopyToAsync($file)
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $copy.GetAwaiter().GetResult() | Out-Null
    [pscustomobject]@{ ExitCode = $process.ExitCode; Stderr = $stderr.GetAwaiter().GetResult() }
  } finally {
    $file.Dispose()
    $process.Dispose()
  }
}

function Invoke-GhApi {
  [OutputType([int])]
  param(
    [Parameter(Mandatory)][AllowEmptyCollection()][string[]]$Arguments,
    [ValidateRange(1, 20)][int]$Attempts = 4,
    [ValidateRange(0, 600)][double]$BaseDelaySeconds = 3,
    [scriptblock]$Sleep = { param([double]$Seconds) Start-Sleep -Milliseconds ([int]($Seconds * 1000)) },
    [Parameter(Mandatory)][IO.Stream]$StandardOutput,
    [Parameter(Mandatory)][IO.TextWriter]$StandardError
  )
  $endpoint = Get-GhApiEndpoint -Arguments $Arguments
  $outFile = [IO.Path]::GetTempFileName()
  try {
    for ($attempt = 1; ; $attempt++) {
      $result = Invoke-GhApiOnce -Arguments $Arguments -OutFile $outFile
      $transient = $result.ExitCode -ne 0 -and (Test-GhApiTransient -ErrorText $result.Stderr)
      $lines = @($result.Stderr -split '\r?\n' | Where-Object { $_.Trim() })
      $lastLine = if ($lines.Count -gt 0) { $lines[-1] } else { "exit code $($result.ExitCode)" }
      if ($transient -and $attempt -lt $Attempts) {
        $delay = $BaseDelaySeconds * [math]::Pow(2, $attempt - 1)
        $StandardError.WriteLine("gh api ${endpoint}: attempt $attempt of $Attempts failed ($lastLine); retrying in ${delay}s.")
        if ($delay -gt 0) { & $Sleep $delay }
        continue
      }
      $in = [IO.File]::OpenRead($outFile)
      try { $in.CopyTo($StandardOutput) } finally { $in.Dispose() }
      $StandardOutput.Flush()
      $StandardError.Write($result.Stderr)
      if ($transient) {
        $StandardError.WriteLine("::error::gh api $endpoint failed $Attempts times with a transient error; last: $lastLine")
      }
      $StandardError.Flush()
      return $result.ExitCode
    }
  } finally {
    Remove-Item -LiteralPath $outFile -ErrorAction SilentlyContinue
  }
}

if ($MyInvocation.InvocationName -eq '.') { return }

$attempts = if ($env:GH_API_ATTEMPTS) { [int]$env:GH_API_ATTEMPTS } else { 4 }
$delay = if ($null -ne $env:GH_API_RETRY_DELAY_SECONDS -and $env:GH_API_RETRY_DELAY_SECONDS -ne '') { [double]$env:GH_API_RETRY_DELAY_SECONDS } else { 3 }
$stdout = [Console]::OpenStandardOutput()
try {
  $code = Invoke-GhApi -Arguments @($args) -Attempts $attempts -BaseDelaySeconds $delay -StandardOutput $stdout -StandardError ([Console]::Error)
} finally {
  $stdout.Dispose()
}
exit $code

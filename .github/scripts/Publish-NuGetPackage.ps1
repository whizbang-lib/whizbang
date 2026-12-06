#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Pushes every .nupkg in a folder to nuget.org one at a time, skipping versions already there.

.DESCRIPTION
    The push used to be one `dotnet nuget push "./packages/*.nupkg"` call. On a slow nuget.org the largest
    package (the CLI, tens of MB) outran the push's default 300-second timeout, the retry uploaded it again from
    the start, the job reached its time limit and was canceled, and every package after it in the list was never
    pushed (#2839). So now:

      - each package is pushed on its own, smallest first, so one large or slow package cannot hold back the rest;
      - before every attempt nuget.org's flat container is asked (HEAD) whether that version already exists, so a
        re-run, or a retry after a push that timed out but landed, uploads nothing twice; when nuget.org cannot
        answer, the push goes ahead (--skip-duplicate keeps it safe);
      - every push carries an explicit --timeout (-TimeoutSeconds) and up to -Attempts tries of its own;
      - no attempt starts that could not finish inside -BudgetSeconds, so the step ends on its own with a summary
        rather than being canceled by the job timeout;
      - a failed package never stops the ones after it. The step summary lists every package as pushed, skipped
        or failed, and the script exits 1 when any package is still missing at the end (or there was nothing to
        push, or no API key), 0 otherwise.

    The API key is read from the NUGET_API_KEY environment variable and is never written out. Used by the
    "Push to NuGet" step of .github/workflows/nuget-push.yml.

.PARAMETER PackageDirectory
    The folder holding the .nupkg files.

.PARAMETER TimeoutSeconds
    The --timeout of each push, sized for the largest package on a slow nuget.org.

.PARAMETER Attempts
    Tries per package.

.PARAMETER BudgetSeconds
    The whole push's time budget. Keep it below the step's timeout-minutes.

.EXAMPLE
    NUGET_API_KEY=... pwsh .github/scripts/Publish-NuGetPackage.ps1 -PackageDirectory ./packages -TimeoutSeconds 1200
#>

param(
    [string]$PackageDirectory = './packages',
    [string]$Source = 'https://api.nuget.org/v3/index.json',
    [string]$FlatContainer = 'https://api.nuget.org/v3-flatcontainer',
    [ValidateRange(1, 86400)][int]$TimeoutSeconds = 1200,
    [ValidateRange(1, 10)][int]$Attempts = 3,
    [ValidateRange(0, 600)][int]$RetryDelaySeconds = 30,
    [ValidateRange(1, 86400)][int]$BudgetSeconds = 3300,
    [string]$SummaryFile = $env:GITHUB_STEP_SUMMARY
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression.FileSystem

# This script's own arguments, kept before anything else can shadow them.
$entry = @{
  PackageDirectory = $PackageDirectory; Source = $Source; FlatContainer = $FlatContainer; TimeoutSeconds = $TimeoutSeconds
  Attempts = $Attempts; RetryDelaySeconds = $RetryDelaySeconds; BudgetSeconds = $BudgetSeconds; SummaryFile = $SummaryFile
}

# The id and version a package declares in its nuspec. Read from the nuspec, not the file name: a name such as
# A.B.1.0.0-alpha.1.nupkg does not say where the id ends.
function Get-NuGetPackageIdentity {
  param([Parameter(Mandatory)][string]$Path)
  $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
  try {
    $nuspec = $zip.Entries | Where-Object { $_.FullName -notmatch '/' -and $_.Name -like '*.nuspec' } | Select-Object -First 1
    if (-not $nuspec) { throw "$Path has no .nuspec at its root" }
    $reader = [System.IO.StreamReader]::new($nuspec.Open())
    try { [xml]$xml = $reader.ReadToEnd() } finally { $reader.Dispose() }
  }
  finally { $zip.Dispose() }
  $metadata = $xml.package.metadata
  [pscustomobject]@{ Id = [string]$metadata.id; Version = [string]$metadata.version }
}

# Where nuget.org's flat container keeps a version: id and version lowercased, build metadata dropped.
function Get-FlatContainerUrl {
  param([Parameter(Mandatory)][string]$FlatContainer, [Parameter(Mandatory)][string]$Id, [Parameter(Mandatory)][string]$Version)
  $id = $Id.ToLowerInvariant()
  $version = ($Version -split '\+', 2)[0].ToLowerInvariant()
  "$($FlatContainer.TrimEnd('/'))/$id/$version/$id.$version.nupkg"
}

# $true when nuget.org has the version, $false when it answers that it does not, $null when it cannot say.
function Test-NuGetPackagePublished {
  param([Parameter(Mandatory)][string]$Url, [Parameter(Mandatory)][scriptblock]$Probe)
  try { $status = [int](& $Probe $Url) }
  catch {
    Write-Host "Could not ask nuget.org about ${Url}: $($_.Exception.Message); pushing anyway."
    return $null
  }
  if ($status -eq 200) { return $true }
  if ($status -eq 404) { return $false }
  Write-Host "nuget.org answered $status for $Url; pushing anyway."
  return $null
}

# The arguments of one `dotnet nuget push`: one file, an explicit timeout, and --skip-duplicate so a version that
# landed between the check and the push is not an error.
function Get-NuGetPushArgument {
  param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$ApiKey,
    [Parameter(Mandatory)][int]$TimeoutSeconds)
  @('nuget', 'push', $Path, '--api-key', $ApiKey, '--source', $Source, '--timeout', "$TimeoutSeconds", '--skip-duplicate')
}

# One package: check, push, retry. Returns its result; never throws for a failed push.
function Publish-OneNuGetPackage {
  param([Parameter(Mandatory)]$Package, [Parameter(Mandatory)][hashtable]$Settings, [Parameter(Mandatory)][datetime]$Deadline)
  $s = $Settings
  $url = Get-FlatContainerUrl -FlatContainer $s.FlatContainer -Id $Package.Id -Version $Package.Version
  $result = [pscustomobject]@{ Id = $Package.Id; Version = $Package.Version; File = $Package.File; Outcome = 'failed'; Attempts = 0; Detail = '' }
  for ($attempt = 1; $attempt -le $s.Attempts; $attempt++) {
    if ((Test-NuGetPackagePublished -Url $url -Probe $s.Probe) -eq $true) {
      if ($result.Attempts -eq 0) { $result.Outcome = 'skipped'; $result.Detail = 'already on nuget.org' }
      else { $result.Outcome = 'pushed'; $result.Detail = "found on nuget.org after attempt $($result.Attempts) reported failure" }
      return $result
    }
    if ((& $s.Now).AddSeconds($s.TimeoutSeconds) -gt $Deadline) {
      $result.Detail = "out of time: another attempt could not finish inside the $($s.BudgetSeconds)s budget"
      return $result
    }
    $result.Attempts = $attempt
    Write-Host "Pushing $($Package.Id) $($Package.Version) (attempt $attempt of $($s.Attempts))"
    $arguments = Get-NuGetPushArgument -Path $Package.Path -Source $s.Source -ApiKey $s.ApiKey -TimeoutSeconds $s.TimeoutSeconds
    $exitCode = [int](& $s.Push $arguments)
    if ($exitCode -eq 0) {
      $result.Outcome = 'pushed'
      $result.Detail = if ($attempt -gt 1) { "on attempt $attempt" } else { '' }
      return $result
    }
    Write-Host "Push of $($Package.Id) failed with exit code $exitCode."
    $result.Detail = "push failed (exit $exitCode) on all $attempt attempt(s)"
    if ($attempt -lt $s.Attempts) { & $s.Sleep $s.RetryDelaySeconds }
  }
  $result
}

function Write-PublishSummary {
  param([object[]]$Results, [string]$SummaryFile)
  if (-not $SummaryFile) { return }
  $count = { param($o) @($Results | Where-Object Outcome -eq $o).Count }
  $lines = [System.Collections.Generic.List[string]]::new()
  $lines.Add('### NuGet push')
  $lines.Add('')
  $lines.Add("$(& $count 'pushed') pushed, $(& $count 'skipped') skipped, $(& $count 'failed') failed")
  $lines.Add('')
  $lines.Add('| Package | Version | Outcome | Attempts | Detail |')
  $lines.Add('|---|---|---|---|---|')
  foreach ($r in $Results) { $lines.Add("| ``$($r.Id)`` | ``$($r.Version)`` | $($r.Outcome) | $($r.Attempts) | $($r.Detail) |") }
  $lines.Add('')
  Add-Content -Path $SummaryFile -Value $lines
}

<#
    Every package in -PackageDirectory, smallest first, each checked and pushed on its own. Probe (url -> HTTP status),
    Push (arguments -> exit code), Now and Sleep are nuget.org, dotnet, the clock and the wait.
#>
function Publish-NuGetPackageSet {
  param(
    [Parameter(Mandatory)][string]$PackageDirectory, [Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$ApiKey,
    [Parameter(Mandatory)][string]$FlatContainer, [int]$TimeoutSeconds = 1200, [int]$Attempts = 3, [int]$RetryDelaySeconds = 30,
    [int]$BudgetSeconds = 3300, [Parameter(Mandatory)][scriptblock]$Probe, [Parameter(Mandatory)][scriptblock]$Push,
    [Parameter(Mandatory)][scriptblock]$Now, [Parameter(Mandatory)][scriptblock]$Sleep, [string]$SummaryFile = ''
  )
  $settings = @{
    Source = $Source; ApiKey = $ApiKey; FlatContainer = $FlatContainer; TimeoutSeconds = $TimeoutSeconds; Attempts = $Attempts
    RetryDelaySeconds = $RetryDelaySeconds; BudgetSeconds = $BudgetSeconds; Probe = $Probe; Push = $Push; Now = $Now; Sleep = $Sleep
  }
  $deadline = (& $Now).AddSeconds($BudgetSeconds)
  $files = @(Get-ChildItem -Path $PackageDirectory -Filter '*.nupkg' -File | Sort-Object Length, Name)
  $results = foreach ($file in $files) {
    $identity = Get-NuGetPackageIdentity -Path $file.FullName
    $package = [pscustomobject]@{ Id = $identity.Id; Version = $identity.Version; File = $file.Name; Path = $file.FullName }
    Publish-OneNuGetPackage -Package $package -Settings $settings -Deadline $deadline
  }
  $results = @($results)
  Write-PublishSummary -Results $results -SummaryFile $SummaryFile
  , $results
}

# The whole run: 0 when every package is on nuget.org (pushed or skipped), 1 otherwise.
function Invoke-NuGetPackagePublish {
  param(
    [Parameter(Mandatory)][string]$PackageDirectory, [string]$ApiKey, [string]$Source = 'https://api.nuget.org/v3/index.json',
    [string]$FlatContainer = 'https://api.nuget.org/v3-flatcontainer', [int]$TimeoutSeconds = 1200, [int]$Attempts = 3,
    [int]$RetryDelaySeconds = 30, [int]$BudgetSeconds = 3300, [Parameter(Mandatory)][scriptblock]$Probe,
    [Parameter(Mandatory)][scriptblock]$Push, [Parameter(Mandatory)][scriptblock]$Now, [Parameter(Mandatory)][scriptblock]$Sleep,
    [string]$SummaryFile = ''
  )
  if (-not $ApiKey) {
    Write-Host '::error title=NuGet push::No API key (NUGET_API_KEY is empty); nothing was pushed.'
    return 1
  }
  $results = Publish-NuGetPackageSet -PackageDirectory $PackageDirectory -Source $Source -ApiKey $ApiKey -FlatContainer $FlatContainer `
    -TimeoutSeconds $TimeoutSeconds -Attempts $Attempts -RetryDelaySeconds $RetryDelaySeconds -BudgetSeconds $BudgetSeconds `
    -Probe $Probe -Push $Push -Now $Now -Sleep $Sleep -SummaryFile $SummaryFile
  if ($results.Count -eq 0) {
    Write-Host "::error title=NuGet push::No .nupkg files in $PackageDirectory."
    return 1
  }
  $failed = @($results | Where-Object Outcome -eq 'failed')
  foreach ($r in $results) { Write-Host "$($r.Outcome): $($r.Id) $($r.Version) $($r.Detail)" }
  if ($failed.Count -gt 0) {
    Write-Host "::error title=NuGet push::$($failed.Count) of $($results.Count) package(s) not on nuget.org: $(($failed | ForEach-Object { "$($_.Id) $($_.Version)" }) -join ', ')"
    return 1
  }
  return 0
}

# Dot-sourcing for tests loads the functions without doing anything.
if ($MyInvocation.InvocationName -eq '.') { return }

$code = Invoke-NuGetPackagePublish @entry -ApiKey $env:NUGET_API_KEY `
  -Probe { param([string]$Url) (Invoke-WebRequest -Method Head -Uri $Url -TimeoutSec 60 -SkipHttpErrorCheck).StatusCode } `
  -Push { param([string[]]$Arguments) & dotnet @Arguments | Out-Host; $LASTEXITCODE } `
  -Now { [datetime]::UtcNow } -Sleep { param([int]$Seconds) Start-Sleep -Seconds $Seconds }
exit $code

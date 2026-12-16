#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Publishes every runnable sample with native AOT and fails on any publish error or trim/AOT warning (#3117).

.DESCRIPTION
    Each runnable sample is published with -p:WhizbangSamplesPublishAot=true, which the samples' Directory.Build.props
    turns into PublishAot=true on the sample projects alone (a global -p:PublishAot=true would also reach the
    netstandard2.0 source generators and fail there, NETSDK1207). A host is published as a native executable; a
    library sample as a native shared library with its assembly rooted (samples/Directory.Build.targets), so the native
    compiler reads all of it either way.

    A sample passes when the publish exits 0, writes its native output, and prints no IL2xxx/IL3xxx warning. The
    samples' own suppressions of those warnings were removed, so a warning here is real.

    A sample that cannot pass yet is listed in .github/samples-aot-known-failures.txt with the issue that owns it.
    The job fails when a sample fails and is not listed, and also when a listed sample now passes, so the list only
    shrinks. The results go to the console and, when -SummaryPath is given, to the step summary.

    Exit 0: no problem. Exit 1: a problem, each one printed.

.PARAMETER Runtime
    The runtime identifier to publish for. Default: linux-x64.

.PARAMETER OutputRoot
    The folder each sample is published into, one subfolder per sample. Default: artifacts/samples-aot.

.PARAMETER LogRoot
    The folder each publish's full log is written to. Default: artifacts/samples-aot-logs.

.PARAMETER SummaryPath
    A markdown file to append the results to (GITHUB_STEP_SUMMARY in CI). Default: none.

.EXAMPLE
    pwsh .github/scripts/Publish-SamplesAot.ps1 -SummaryPath $env:GITHUB_STEP_SUMMARY
#>

param(
    [Parameter()]
    [string]$Runtime = 'linux-x64',

    [Parameter()]
    [string]$OutputRoot = 'artifacts/samples-aot',

    [Parameter()]
    [string]$LogRoot = 'artifacts/samples-aot-logs',

    [Parameter()]
    [string]$SummaryPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
$script:KnownFailuresPath = Join-Path $script:RepoRoot '.github' 'samples-aot-known-failures.txt'

# The runnable samples: what a consumer would deploy. A host is an executable; a library sample is the code a
# consuming service would write, with no host of its own.
function Get-RunnableSample {
  @(
    @{ Project = 'samples/CentralService/CentralService.Sample.csproj'; Kind = 'Executable' }
    @{ Project = 'samples/CollectiveEvents/CollectiveEvents.Sample.csproj'; Kind = 'Library' }
    @{ Project = 'samples/CustomerFanOut/CustomerFanOut.Sample/CustomerFanOut.Sample.csproj'; Kind = 'Library' }
    @{ Project = 'samples/SagaClosingTheBooks/SagaClosingTheBooks.Sample/SagaClosingTheBooks.Sample.csproj'; Kind = 'Library' }
    @{ Project = 'samples/ECommerce/ECommerce.OrderService.API/ECommerce.OrderService.API.csproj'; Kind = 'Executable' }
    @{ Project = 'samples/ECommerce/ECommerce.InventoryWorker/ECommerce.InventoryWorker.csproj'; Kind = 'Executable' }
    @{ Project = 'samples/ECommerce/ECommerce.NotificationWorker/ECommerce.NotificationWorker.csproj'; Kind = 'Executable' }
    @{ Project = 'samples/ECommerce/ECommerce.PaymentWorker/ECommerce.PaymentWorker.csproj'; Kind = 'Executable' }
    @{ Project = 'samples/ECommerce/ECommerce.ShippingWorker/ECommerce.ShippingWorker.csproj'; Kind = 'Executable' }
    @{ Project = 'samples/ECommerce/ECommerce.BFF.API/ECommerce.BFF.API.csproj'; Kind = 'Executable' }
  ) | ForEach-Object { [pscustomobject]$_ }
}

# Why a sample project is not published, or nothing when it should be. Every tracked sample project is either a
# runnable sample or has a reason here (Publish-SamplesAot.Tests.ps1), so a new sample is classified on purpose.
function Get-UnpublishedReason([string]$Project) {
  $name = [System.IO.Path]::GetFileNameWithoutExtension($Project)
  if ($name.EndsWith('AppHost')) { return 'an Aspire host, which launches the services rather than being one' }
  if ($name.Contains('Test')) { return 'a test project or test infrastructure, never deployed' }
  switch ($name) {
    'ECommerce.Contracts' { return 'a library the services reference; published as part of each of them' }
    'ECommerce.ServiceDefaults' { return 'a library the services reference; published as part of each of them' }
    'SagaClosingTheBooks.Contracts' { return 'a library the saga sample references; published as part of it' }
    'ECommerce.UI' { return 'the container project for the Angular UI; it compiles nothing' }
  }
  return $null
}

# The files a native publish of the project may write, any one of which is its output: the executable, or the shared
# library (Linux), which .NET 11 names lib<name>.so and earlier SDKs <name>.so.
function Get-NativeOutputName([string]$Project, [string]$Kind) {
  $name = [System.IO.Path]::GetFileNameWithoutExtension($Project)
  if ($Kind -eq 'Library') { return @("lib$name.so", "$name.so") }
  return @($name)
}

# A trim or AOT warning, or any MSBuild error line.
$script:TrimOrAotWarning = [regex]'\bwarning IL[23]\d{3}\b'
$script:ErrorLine = [regex]'\berror [A-Z]+\d+\b'

function Get-SampleVerdict([string]$Project, [int]$ExitCode, [bool]$NativeOutputPresent, [string[]]$Output) {
  # MSBuild prints each warning and error inline and again, indented, in its summary.
  $findings = [System.Collections.Generic.List[string]]::new()
  foreach ($line in @($Output | Where-Object { $_ -and ($TrimOrAotWarning.IsMatch($_) -or $ErrorLine.IsMatch($_)) } |
      ForEach-Object { $_.Trim() } | Select-Object -Unique)) {
    $findings.Add($line)
  }
  if ($ExitCode -ne 0 -and $findings.Count -eq 0) { $findings.Add("dotnet publish exited $ExitCode") }
  if ($ExitCode -eq 0 -and -not $NativeOutputPresent) { $findings.Add('no native output was written') }
  return [pscustomobject]@{ Project = $Project; Passed = ($findings.Count -eq 0); Findings = $findings.ToArray() }
}

# One entry per line: <project> #<issue> [#<issue>...] <reason>, naming every issue that stands in the way. Blank
# lines and # comments are skipped.
function ConvertFrom-KnownFailure([string[]]$Line) {
  foreach ($entry in @($Line | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })) {
    if ($entry -notmatch '^(?<project>\S+)\s+(?<issues>#\d+(\s+#\d+)*)\s+(?<reason>[^#\s].*)$') {
      throw "Known failure '$entry' names no issue and reason: write <project> #<issue> <reason>."
    }
    $issues = [int[]]@($Matches.issues -split '\s+' | ForEach-Object { $_.TrimStart('#') })
    [pscustomobject]@{ Project = $Matches.project; Issue = $issues; Reason = $Matches.reason.Trim() }
  }
}

function Format-IssueList([int[]]$Issue) {
  return (@($Issue | ForEach-Object { "#$_" }) -join ', ')
}

function Read-KnownFailure {
  ConvertFrom-KnownFailure -Line @(Get-Content $script:KnownFailuresPath)
}

# What fails the job: a sample that fails and is not listed, a listed sample that now publishes, and a listed sample
# that was not published at all.
function Compare-SampleVerdict([object[]]$Verdict, [object[]]$KnownFailure) {
  foreach ($v in $Verdict) {
    $known = @($KnownFailure | Where-Object Project -EQ $v.Project)
    if (-not $v.Passed -and $known.Count -eq 0) {
      "$($v.Project) fails native AOT publish: $(@($v.Findings)[0])"
    }
    elseif ($v.Passed -and $known.Count -gt 0) {
      "$($v.Project) now publishes with native AOT; remove it from .github/samples-aot-known-failures.txt ($(Format-IssueList $known[0].Issue))"
    }
  }
  foreach ($k in $KnownFailure) {
    if ($k.Project -notin @($Verdict | ForEach-Object Project)) {
      "$($k.Project) is a known failure but was not published; remove it from .github/samples-aot-known-failures.txt"
    }
  }
}

function Format-SampleSummary([object[]]$Verdict, [object[]]$KnownFailure, [string[]]$Problem) {
  $sb = [System.Text.StringBuilder]::new()
  [void]$sb.AppendLine('## Samples: native AOT publish')
  [void]$sb.AppendLine()
  [void]$sb.AppendLine('| Sample | Result |')
  [void]$sb.AppendLine('|---|---|')
  foreach ($v in $Verdict) {
    $known = @($KnownFailure | Where-Object Project -EQ $v.Project)
    $result = if ($v.Passed) { 'publishes' } elseif ($known.Count) { "known failure ($(Format-IssueList $known[0].Issue))" } else { '**fails**' }
    [void]$sb.AppendLine("| ``$($v.Project)`` | $result |")
  }
  if ($Problem) {
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('### Problems')
    foreach ($p in $Problem) { [void]$sb.AppendLine("- $p") }
  }
  foreach ($v in @($Verdict | Where-Object { -not $_.Passed })) {
    [void]$sb.AppendLine()
    [void]$sb.AppendLine("<details><summary>$($v.Project)</summary>")
    [void]$sb.AppendLine()
    [void]$sb.AppendLine('```')
    foreach ($f in $v.Findings) { [void]$sb.AppendLine($f) }
    [void]$sb.AppendLine('```')
    [void]$sb.AppendLine('</details>')
  }
  return $sb.ToString()
}

if ($MyInvocation.InvocationName -eq '.') { return }

$known = @(Read-KnownFailure)
$verdicts = foreach ($sample in Get-RunnableSample) {
  $name = [System.IO.Path]::GetFileNameWithoutExtension($sample.Project)
  $out = Join-Path $OutputRoot $name
  $log = Join-Path $LogRoot "$name.log"
  New-Item -ItemType Directory -Force -Path $out, $LogRoot | Out-Null
  Write-Host "::group::Publish $($sample.Project)"
  # -f: the standalone samples restore for every framework (Directory.Build.props), so a publish names one.
  $output = & dotnet publish (Join-Path $RepoRoot $sample.Project) -c Release -f net11.0 -r $Runtime `
    -p:WhizbangSamplesPublishAot=true -o $out -nologo 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $log
  $exitCode = $LASTEXITCODE
  Write-Host '::endgroup::'
  $present = @(Get-NativeOutputName -Project $sample.Project -Kind $sample.Kind | Where-Object { Test-Path (Join-Path $out $_) }).Count -gt 0
  $v = Get-SampleVerdict -Project $sample.Project -ExitCode $exitCode -NativeOutputPresent $present -Output $output
  Write-Host "$($sample.Project): $(if ($v.Passed) { 'publishes' } else { 'fails' })"
  $v
}

$problems = @(Compare-SampleVerdict -Verdict @($verdicts) -KnownFailure $known)
$summary = Format-SampleSummary -Verdict @($verdicts) -KnownFailure $known -Problem $problems
Write-Host $summary
if ($SummaryPath) { Add-Content -Path $SummaryPath -Value $summary }
foreach ($p in $problems) { Write-Host "::error::$p" }
exit ([int]($problems.Count -gt 0))

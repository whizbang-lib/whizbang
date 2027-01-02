#!/usr/bin/env pwsh
# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Runs all test projects in the Whizbang solution with parallel execution and detailed reporting.

.DESCRIPTION
    This script executes all test projects using dotnet test with Microsoft.Testing.Platform (MTP)
    in .NET 10, leveraging parallel test module execution for maximum performance.

    The script uses `dotnet test --max-parallel-test-modules` which allows multiple test projects
    to run concurrently, similar to what you see in VS Code Test Explorer.

.PARAMETER MaxParallel
    Maximum number of test projects to run in parallel (default: CPU core count; 1 in an integration run that
    tests more than one framework, as a release build does, since each framework's copy of a project shares the
    same broker and database server)

.PARAMETER ProjectFilter
    Run only the test projects whose NAME matches this regular expression (e.g., "Core", "EFCore\.Postgres",
    "^Whizbang\.Core\.Tests$"). The name is the project's file name without .csproj or .dll, such as
    Whizbang.Data.EFCore.Postgres.Tests; never its path, so a pattern such as "Postgres\.Tests[/\\]" matches nothing.
    The same rule applies at every step (the build, -CountTests, -Coverage and test discovery), and a pattern that
    selects no project fails before anything builds, naming the pattern (#2974).

.PARAMETER ExcludeProjectFilter
    Leave out the test projects whose NAME matches this regular expression, by the same rule as -ProjectFilter. It
    applies on its own ("everything except X") as well as with -ProjectFilter or -Tag. A pattern that excludes no
    project fails before anything builds, as do an include and an exclude that together leave none (#2974).

.PARAMETER TestFilter
    Filter to specific tests by name pattern using --treenode-filter (e.g., "ProcessWorkBatchAsync")
    Pattern: /*/*/*/*{Filter}* (matches test names containing the filter string)
    Uses MTP tree filter syntax for TUnit compatibility

.PARAMETER Verbose
    Show detailed test output for each project

.PARAMETER Mode
    Test execution mode (default: All)

    Verbose modes (full output):
    - All: ALL tests (default): Unit, Component and Integration projects
    - Unit: unit tests only
    - Component: component tests only (real workers and threads, no infrastructure)
    - Integration: integration tests only

    AI modes (sparse output, token-efficient):
    - Ai: ALL tests
    - AiUnit: unit tests only (fast)
    - AiComponent: component tests only
    - AiIntegrations: integration tests only

    A project's <WhizbangTestType> decides which modes select it; see $WhizbangTestTypes below and
    docs/TEST-PROJECTS.md. Benchmark and Soak projects are never run by this script.

.PARAMETER ProgressInterval
    Progress update interval in seconds for AI modes (default: 60)

.PARAMETER LiveUpdates
    Show progress immediately when test counts change (AI modes only)
    Without this flag, progress respects ProgressInterval for sparse updates

.PARAMETER FailFast
    Stop test execution on first failure. Useful for quickly identifying and fixing issues.
    When enabled, adds --fail-fast flag to dotnet test command.

.PARAMETER NoFailFast
    Force-disable fail-fast (overrides the AI-mode auto-default). Use this when you want
    to see ALL failures across the suite, not just the first one. Shell-friendly: avoids
    the -FailFast:$false trap (zsh expands $false to empty, leaving the switch enabled).

.PARAMETER HangTimeout
    Timeout in seconds to detect hung tests (default: 180). If no output is received for this
    duration, a warning is displayed. After 2x this timeout, the test run is terminated.
    Set to 0 to disable hang detection.

.PARAMETER HangDumpTimeout
    Gives every test module the testing platform's hang dump (--hangdump --hangdump-timeout): after this long
    with no test activity a module writes a dump (dotnet_<pid>_hang.dmp, with the test list in
    dotnet_<pid>_hang.log, in the module's own TestResults beside its DLL, like its other results; one the run
    cannot place goes to TestResults under the repository root), names the tests still running, and is killed, so a hang fails
    the run instead of holding it until a job limit cancels it (#2402). A whole number with s, m or h, e.g. 10m.
    Empty (the default) takes no dump. Every test project references Microsoft.Testing.Extensions.HangDump
    through Directory.Build.props; at 2.0.2 it never fired under `dotnet test`, 2.2.3 and later do
    (.github/scripts/tests/TestSuiteHangDump.Tests.ps1 proves it). Not with -Coverage.

.PARAMETER CrashDumpType
    Gives every test module the testing platform's crash dump (--crashdump --crashdump-type): a module whose process
    the runtime kills (an internal CLR error, an access violation, an Environment.FailFast) writes a dump of this
    type, <module>_<pid>_crash.dmp, with the tests still running in <module>_<id>_crash.sequence.log, to
    TestResults under the repository root (the working directory of `dotnet test`), so a crash leaves something to
    analyze instead of only an exit code (#2446). The hang dump never fires
    on a process that dies. One of Mini, Heap, Triage or Full; CI takes Heap, the managed heap and every thread's
    stack without a full dump's size. Empty (the default) takes no dump. Every test project references
    Microsoft.Testing.Extensions.CrashDump through Directory.Build.props
    (.github/scripts/tests/TestSuiteCrashDump.Tests.ps1 proves the dump is written beside coverage and the hang
    dump). Not with -Coverage.

.PARAMETER Framework
    Runs only the test modules built for this target framework, one of those the build targets (a release build
    targets net10.0 and net11.0). CI runs each framework of a release build as its own job (#2427). Empty (the
    default) runs every framework the build targets.

.PARAMETER CoverageFramework
    The one target framework coverage is measured on (#2135): with -ModuleCoverage and a -Framework other than this
    one, the run collects no coverage, so a release build's net10.0 legs run their tests without it and only the
    net11.0 reports reach the quality gate. Empty (the default), or without -Framework, coverage is collected as asked.

.PARAMETER Cleanup
    Accepted for existing callers and ignored: a run removes no test container (#2952). Several runs can share
    one Docker, and no run owns a Whizbang test container: the shared postgres and rabbitmq and the Service Bus
    emulator pairs are reused from run to run, and Testcontainers' reapers remove themselves when their test
    process ends. -Cleanup:$false is accepted silently; -Cleanup:$true warns and points to -FullCleanup. The value
    may be text, as a shell or remote runner passes it ('$false', 'false', '0'; '$true', 'true', '1') (#2974).

.PARAMETER FullCleanup
    After the run, remove every Whizbang test container (the shared ones included) and every Testcontainers
    reaper on this machine, and prune unused Docker networks and volumes. This breaks any other test run using
    the same Docker, so use it only on a machine no other run is using. The next run recreates the shared
    containers.

.PARAMETER CleanupOnly
    Only run the full cleanup (as -FullCleanup does after a run) without running any tests. Useful for freeing
    resources on a machine no other test run is using.

.PARAMETER ExcludeIntegration
    DEPRECATED: Use -Mode instead. Exclude integration tests from the run.

.PARAMETER AiMode
    DEPRECATED: Use -Mode instead. Enable AI-optimized output.

.EXAMPLE
    ./Run-Tests.ps1
    Runs all tests with automatic parallel detection

.EXAMPLE
    ./Run-Tests.ps1 -MaxParallel 4
    Runs tests with maximum 4 projects in parallel

.EXAMPLE
    ./Run-Tests.ps1 -ProjectFilter "Core"
    Runs only test projects with "Core" in the name

.EXAMPLE
    ./Run-Tests.ps1 -Mode Integration -ExcludeProjectFilter '^Whizbang\.Data\.EFCore\.Postgres\.Tests$'
    Runs every integration test project except Whizbang.Data.EFCore.Postgres.Tests

.EXAMPLE
    ./Run-Tests.ps1 -ProjectFilter "EFCore.Postgres" -TestFilter "ProcessWorkBatchAsync"
    Runs only tests containing "ProcessWorkBatchAsync" in EFCore.Postgres test project

.EXAMPLE
    ./Run-Tests.ps1 -Verbose
    Runs all tests with detailed output

.EXAMPLE
    ./Run-Tests.ps1
    Runs ALL tests with verbose output (default mode)

.EXAMPLE
    ./Run-Tests.ps1 -Mode Ai
    Runs ALL tests with AI-optimized sparse output

.EXAMPLE
    ./Run-Tests.ps1 -Mode AiUnit
    Runs unit tests only with AI-optimized output (fast)

.EXAMPLE
    ./Run-Tests.ps1 -Mode AiIntegrations
    Runs integration tests only with AI-optimized output

.EXAMPLE
    ./Run-Tests.ps1 -Mode Unit
    Runs unit tests only with full verbose output

.EXAMPLE
    ./Run-Tests.ps1 -Mode Integration
    Runs integration tests only with full verbose output

.EXAMPLE
    ./Run-Tests.ps1 -Mode AiComponent
    Runs component tests only with AI-optimized output

.EXAMPLE
    ./Run-Tests.ps1 -Mode Ai -ProgressInterval 30
    Runs tests in AI mode with progress updates every 30 seconds

.EXAMPLE
    ./Run-Tests.ps1 -Mode Ai -ProjectFilter "EFCore.Postgres"
    Runs EFCore.Postgres tests with AI-optimized output

.EXAMPLE
    ./Run-Tests.ps1 -FailFast
    Runs tests and stops immediately on first failure

.EXAMPLE
    ./Run-Tests.ps1 -Mode Ai -FailFast
    Runs all tests including integration tests, stops on first failure

.EXAMPLE
    ./Run-Tests.ps1 -Coverage
    Runs tests with code coverage collection (outputs Cobertura XML)

.EXAMPLE
    ./Run-Tests.ps1 -Mode Unit -Configuration Release -NoBuild -ModuleCoverage
    CI form: the normal dotnet test run, with every test module writing its own line and branch
    coverage (bin/Release/<framework>/TestResults/<guid>.cobertura.xml); no report is generated

.EXAMPLE
    ./Run-Tests.ps1 -TestFilter "Lifecycle"
    Runs all tests with "Lifecycle" in the class or test name
    Pattern: /*/*/*/*Lifecycle*

.EXAMPLE
    ./Run-Tests.ps1 -ProjectFilter "Integration.Tests" -TestFilter "/*/*/*LifecycleTests/*"
    Runs all tests in classes ending with "LifecycleTests" in Integration.Tests project
    Pattern: /Assembly/Namespace/ClassName/TestName
    Example: /*/ECommerce.Integration.Tests.Lifecycle.*/OutboxLifecycleTests/*

.EXAMPLE
    ./Run-Tests.ps1 -TestFilter "/*/*/*/PostPerspective*"
    Runs all tests starting with "PostPerspective" across all projects

.EXAMPLE
    ./Run-Tests.ps1 -TestFilter "/*/Whizbang.Core.Tests/*/*"
    Runs all tests in the Whizbang.Core.Tests assembly

.EXAMPLE
    ./Run-Tests.ps1 -Tag AzureServiceBus
    Runs only test projects tagged with "AzureServiceBus"

.EXAMPLE
    ./Run-Tests.ps1 -Tag Docker
    Runs all test projects that require Docker (tagged with "Docker")

.EXAMPLE
    ./Run-Tests.ps1 -Tag Messaging -Mode AiIntegrations
    Runs all messaging transport integration tests with AI output

.NOTES
    TUnit TreeNode Filter Syntax:
    - Format: /Assembly/Namespace/ClassName/TestName
    - Wildcards: Use * to match any segment
    - Examples:
      * /*/*/*/*SomeTest* - Tests with "SomeTest" anywhere in name
      * /*/*/*Tests/* - All tests in classes ending with "Tests"
      * /*/MyNamespace.*/*/* - All tests in namespace starting with "MyNamespace."
      * /*/*/*/SpecificTest - Only tests named exactly "SpecificTest"

    Common Patterns:
    - Lifecycle tests: -TestFilter "/*/*/*LifecycleTests/*"
    - Integration tests: -ProjectFilter "Integration.Tests"
    - Single class: -TestFilter "/*/YourNamespace/YourClass/*"
    - Single test: -TestFilter "/*/*/*/YourTestName"

.NOTES
    Technology Stack (as of December 2025):
    - .NET 10.0.1 (LTS release, November 2025)
    - TUnit 1.2.11+ (modern source-generated testing framework)
    - Rocks 9.3.0+ (Roslyn-based mocking for AOT compatibility)
    - Microsoft.Testing.Platform 2.0+ (native test runner)

    The global.json configures MTP as the test runner, enabling full integration
    with dotnet test including parallel execution and VS Code Test Explorer.

    This script wraps `dotnet test` to provide:
    - Automatic parallel detection (CPU core count)
    - Native .NET 10 filtering (no manual project loops)
    - Dual output modes:
      * Normal mode: Native MTP progress with animated bars and rich colors
      * AI mode: Sparse progress updates + detailed error diagnostics (75% token reduction)
    - Simplified parameter interface

    Native Filtering (.NET 10):
    - ProjectFilter and ExcludeProjectFilter select by project name (a regular expression) and pass the selected DLLs
      to `--test-modules`
    - TestFilter uses `--treenode-filter` with wildcard patterns (/*/*/*/*{Filter}*)
    - Leverages Microsoft.Testing.Platform filtering for maximum performance
    - Maintains full parallelism across filtered tests

    For more information:
    - TUnit: https://tunit.dev
    - Rocks: https://github.com/JasonBock/Rocks
    - .NET 10: https://dotnet.microsoft.com/download/dotnet/10.0
    - MTP: https://learn.microsoft.com/dotnet/core/testing/microsoft-testing-platform-intro
#>

[CmdletBinding()]
param(
    [int]$MaxParallel = 0,  # 0 = use Environment.ProcessorCount

    [ArgumentCompleter({
        param($commandName, $parameterName, $wordToComplete, $commandAst, $fakeBoundParameters)
        # Get all test project names from the tests/ directory
        $testProjects = Get-ChildItem -Path "$PSScriptRoot/../tests" -Directory -ErrorAction SilentlyContinue |
            Where-Object { Test-Path "$($_.FullName)/*.csproj" } |
            ForEach-Object { $_.Name -replace '\.Tests$', '' }

        # Also get sample test projects
        $sampleProjects = Get-ChildItem -Path "$PSScriptRoot/../samples" -Recurse -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -like "*.Tests" -and (Test-Path "$($_.FullName)/*.csproj") } |
            ForEach-Object { $_.Name -replace '\.Tests$', '' }

        # Combine and filter based on what user has typed
        $allProjects = $testProjects + $sampleProjects | Sort-Object -Unique
        $allProjects | Where-Object { $_ -like "*$wordToComplete*" } | ForEach-Object {
            [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
        }
    })]
    [string]$ProjectFilter = "",

    [string]$TestFilter = "",
    [switch]$VerboseOutput,

    [ValidateSet("All", "Ai", "AiUnit", "AiComponent", "AiIntegrations", "Unit", "Component", "Integration")]
    [string]$Mode = "All",  # Test execution mode: All (verbose), Ai (sparse), AiUnit, AiComponent, AiIntegrations, Unit, Component, Integration

    [int]$ProgressInterval = 60,  # Progress update interval in seconds (Ai modes only)
    [switch]$LiveUpdates,  # Show progress immediately when counts change (Ai modes only)
    [switch]$FailFast,  # Stop on first test failure
    [switch]$NoFailFast,  # Force-disable fail-fast (overrides AI mode auto-default).
                          # Shell-friendly alternative to -FailFast:$false (which breaks
                          # in zsh because $false expands to empty).
    [int]$HangTimeout = 180,  # Seconds of no output before hang warning (0 to disable)
    [ValidatePattern('^[1-9][0-9]*[smh]$', ErrorMessage = '-HangDumpTimeout "{0}" is not a whole number of seconds, minutes or hours, such as 10m.')]
    [string]$HangDumpTimeout = "",  # CI: hang dump after this long with no test activity (e.g. 10m); empty for none
    [ValidateSet("Mini", "Heap", "Triage", "Full")]
    [string]$CrashDumpType = "",  # CI: crash dump of this type when a test process crashes (e.g. Heap); empty for none
    [string]$Framework = "",  # Run only this target framework's modules (e.g. net10.0); empty for every framework the build targets
    [switch]$Coverage,  # Collect code coverage (outputs Cobertura XML to TestResults/)
    [switch]$ModuleCoverage,  # CI: each test module collects its own line AND branch coverage
                              # (MTP --coverage, cobertura) inside the normal `dotnet test` run.
                              # No report is generated; the CI quality job merges the files.
    [string]$CoverageFramework = "",  # CI: -ModuleCoverage applies only when -Framework is empty or this framework (#2135)

    [switch]$ReportTrx,  # Emit TRX result files (TestResults/*.trx) for CI test-status publishing

    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",  # Build configuration (Debug or Release)

    [string]$ExcludeProjectFilter = "",  # Exclude projects matching this pattern (regex)

    [ArgumentCompleter({
        param($commandName, $parameterName, $wordToComplete, $commandAst, $fakeBoundParameters)
        # Get all unique tags from test projects
        $repoRoot = Split-Path -Parent $PSScriptRoot
        $tags = @()
        Get-ChildItem -Path "$repoRoot/tests", "$repoRoot/samples" -Recurse -Filter "*.csproj" -ErrorAction SilentlyContinue |
            ForEach-Object {
                $content = Get-Content $_.FullName -Raw -ErrorAction SilentlyContinue
                if ($content -match '<WhizbangTestTags>([^<]+)</WhizbangTestTags>') {
                    $tags += $matches[1] -split ';'
                }
            }
        $tags | Sort-Object -Unique | Where-Object { $_ -like "*$wordToComplete*" } | ForEach-Object {
            [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
        }
    })]
    [string]$Tag = "",  # Filter by WhizbangTestTags (e.g., "AzureServiceBus", "Docker", "Messaging")

    [object]$Cleanup = $true,  # Ignored (#2952): accepted so existing callers keep working. See -FullCleanup. Text too (#2974)
    [switch]$FullCleanup,  # After the run, remove every Whizbang test container and reaper, and prune (#2952)
    [switch]$CleanupOnly,  # Only run the full cleanup, don't run tests
    [switch]$CountTests,  # Count tests per project and summarize, then exit (no build, no run)
    [switch]$NoBuild,  # Skip building, use existing build artifacts (for CI when artifacts are pre-built)
    [bool]$Fast = $true,  # Disable analyzers, XML docs, and code style enforcement for faster builds. Use -Fast:$false for full analysis

    [string]$LogFile = "",  # Tee output to file (verbose to file, sparse to console)

    [ValidateSet("All", "Ai", "AiUnit", "AiComponent", "AiIntegrations", "Unit", "Component", "Integration")]
    [string]$LogMode = "",  # Log file verbosity (defaults to -Mode if not specified)

    [ValidateSet("Text", "Json")]
    [string]$OutputFormat = "Text",  # Output format: Text (human-readable) or Json (machine-readable)

    [switch]$NoHeader,  # Suppress the branded header (used when called from Run-PR.ps1)

    [switch]$NoReport,  # Skip coverage report generation (used when Run-PR handles it)

    # Parent progress context (passed by Run-PR.ps1 for progress bar updates)
    [double]$ParentStartTime = 0,    # Parent start time as Unix epoch seconds
    [double]$ParentTotalEstSec = 0,  # Total estimated seconds for all parent steps
    [double]$StepEstSec = 0,         # Estimated seconds for this step
    [int]$ParentStepNumber = 0,      # Current step number in parent
    [int]$ParentTotalSteps = 0,      # Total steps in parent

    [switch]$CleanLogs,     # Remove log files and coverage reports before running
    [switch]$CleanMetrics,  # Remove JSONL history/metrics files before running
    [switch]$CleanAll,      # Remove all logs, metrics, and reports before running

    # Legacy parameters (deprecated, use -Mode instead)
    [bool]$ExcludeIntegration,
    [switch]$AiMode
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

# Import shared PR readiness module
Import-Module (Join-Path $PSScriptRoot "lib" "PR-Readiness-Common.psm1") -Force
# The run's pass/fail verdict, including a crashed test process (#2231)
$testRunVerdictModule = Join-Path $PSScriptRoot "lib" "TestRunVerdict.psm1"
Import-Module $testRunVerdictModule -Force
# Each test module's results back beside its DLL (Testing Platform 2.5 writes them under the working directory)
Import-Module (Join-Path $PSScriptRoot "lib" "ModuleTestResults.psm1") -Force
# The test modules' own stall report (#2733): the settings that turn it on, and printing what the modules wrote.
Import-Module (Join-Path $PSScriptRoot "lib" "StalledTestReport.psm1") -Force
# Which run's reports a coverage gate counts, and a failed run's full output on disk (#3235)
Import-Module (Join-Path $PSScriptRoot "lib" "RunCoverageReports.psm1") -Force
$failedTestOutputModule = Join-Path $PSScriptRoot "lib" "FailedTestOutput.psm1"
Import-Module $failedTestOutputModule -Force
# How many test modules run at once: one at a time for an integration run on several frameworks
Import-Module (Join-Path $PSScriptRoot "lib" "TestModuleParallelism.psm1") -Force

# Build fast-mode MSBuild args (disable analyzers, XML docs, code style)
$fastBuildArgs = @()
if ($Fast) {
    $fastBuildArgs = @('/p:RunAnalyzers=false', '/p:GenerateDocumentationFile=false', '/p:EnforceCodeStyleInBuild=false')
}

# Handle cleanup flags
$repoRoot = Split-Path -Parent $PSScriptRoot
if ($CleanAll) {
    Write-Host "Cleaning all logs, metrics, and reports..." -ForegroundColor Yellow
    Invoke-CleanAll -RepoRoot $repoRoot
} elseif ($CleanLogs -or $CleanMetrics) {
    if ($CleanLogs) { Invoke-CleanLogs -RepoRoot $repoRoot }
    if ($CleanMetrics) { Invoke-CleanMetrics -RepoRoot $repoRoot }
}

# Handle legacy parameters (for backward compatibility)
if ($PSBoundParameters.ContainsKey('AiMode') -or $PSBoundParameters.ContainsKey('ExcludeIntegration')) {
    Write-Warning "Parameters -AiMode and -ExcludeIntegration are deprecated. Use -Mode instead."
    if ($AiMode -and $PSBoundParameters.ContainsKey('ExcludeIntegration') -and -not $ExcludeIntegration) {
        $Mode = "Ai"  # AI mode with all tests
    } elseif ($AiMode) {
        $Mode = "AiUnit"  # AI mode with unit tests only
    } elseif ($PSBoundParameters.ContainsKey('ExcludeIntegration') -and -not $ExcludeIntegration) {
        $Mode = "Ai"  # All tests (was Full)
    } else {
        $Mode = "Unit"  # Verbose unit tests only
    }
}

# Every <WhizbangTestType> a project may declare, and how this script runs it. Selection reads this
# table and nothing else, so a type missing here is never selected by any mode and its tests silently
# stop running. .github/scripts/Test-WhizbangTestType.ps1 fails when a project declares a type this
# table lacks, or a mode here that -Mode and -LogMode do not accept (#1264).
#   Modes  the -Mode values that run this type alone (verbose, then AI).
#   InAll  whether -Mode All and -Mode Ai run it.
#   RunBy  for a type this script never runs: what does.
$WhizbangTestTypes = [ordered]@{
    Unit        = @{ Modes = @('Unit', 'AiUnit'); InAll = $true }
    Component   = @{ Modes = @('Component', 'AiComponent'); InAll = $true }
    Integration = @{ Modes = @('Integration', 'AiIntegrations'); InAll = $true }
    Benchmark   = @{ Modes = @(); InAll = $false; RunBy = 'BenchmarkDotNet: dotnet run -c Release in the benchmark project' }
    Soak        = @{ Modes = @(); InAll = $false; RunBy = 'scripts/Run-Soak.ps1' }
    NativeAot   = @{ Modes = @(); InAll = $false; RunBy = 'Test · Native AOT in .github/workflows/ci.yml: published with PublishAot and run as a native executable' }
}

# Derive settings from Mode
$useAiOutput = $Mode -in @("Ai", "AiUnit", "AiComponent", "AiIntegrations")
$useVerboseLogging = $Mode -in @("Unit", "Component", "Integration")  # Verbose log-format output for human-readable modes
$selectedTestTypes = @(foreach ($type in $WhizbangTestTypes.Keys) {
    $entry = $WhizbangTestTypes[$type]
    if (($Mode -in @("All", "Ai") -and $entry.InAll) -or $Mode -in $entry.Modes) { $type }
})
$includeIntegrationTests = $selectedTestTypes -contains "Integration"
$onlyIntegrationTests = $includeIntegrationTests -and $selectedTestTypes.Count -eq 1

# Suppress progress bars in AI mode
if ($useAiOutput) {
    $ProgressPreference = 'SilentlyContinue'
}

# FailFast defaults to true in AI modes (stop on first failure to save time).
# -NoFailFast force-disables it (shell-friendly alternative to -FailFast:$false,
# which breaks in zsh where $false expands to empty).
#
# It must NOT default on for a coverage run. Fail-fast cancels every test still running the
# moment one fails, and a cancelled test contributes no coverage -- so one flaky test truncates
# its entire project exactly the way a stall-kill does, the project is marked failed, and its
# lines leave the denominator. Run 15 lost all of Whizbang.Data.EFCore.Postgres.Tests to a single
# latency assertion that failed at 10.5 s; the twelve further "failures" in that project were
# fail-fast collateral, every one cancelled at 0 ms. Measuring coverage with fail-fast on is
# self-defeating: the flakier the suite, the less of it the number describes.
#
# Coverage is measured on one framework (#2135). Each framework is a compilation of its own, and with runtime async on
# (it is off since #3384) their async methods differ too, so a merge of both builds' reports describes neither and the
# whole-library gate misreads lines; a leg on another framework runs its tests without collecting.
if ($ModuleCoverage -and $CoverageFramework -and $Framework -and $Framework -ne $CoverageFramework) {
    Write-Host "Coverage is measured on $CoverageFramework only; this $Framework leg runs its tests without collecting it."
    $ModuleCoverage = $false
}

if ($NoFailFast) {
    $FailFast = $false
} elseif ($useAiOutput -and -not $PSBoundParameters.ContainsKey('FailFast')) {
    $FailFast = -not ($Coverage -or $ModuleCoverage)
}

# -Coverage runs each project through its own `dotnet run` and writes a report; -ModuleCoverage
# adds collection to the single `dotnet test` run. Combined, the second would silently not apply.
# A refused combination of parameters, named. Not Write-Error: under the error trap below and
# $ErrorActionPreference = Stop it prints only "ScriptHalted", and the message is lost.
function Exit-RefusedParameters([string]$Message) {
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::error::$Message" } else { Write-Host $Message -ForegroundColor Red }
    exit 1
}

if ($Coverage -and $ModuleCoverage) {
    Exit-RefusedParameters "-Coverage and -ModuleCoverage are alternatives; pass one."
}

# -Coverage runs each project through its own `dotnet run`, which the hang dump options below never reach.
if ($Coverage -and $HangDumpTimeout) {
    Exit-RefusedParameters "-HangDumpTimeout and -Coverage cannot be combined: -Coverage runs each project on its own, without the hang dump."
}
if ($Coverage -and $CrashDumpType) {
    Exit-RefusedParameters "-CrashDumpType and -Coverage cannot be combined: -Coverage runs each project on its own, without the crash dump."
}

# Initialize tee logging if -LogFile is specified
if ($LogFile) {
    $effectiveLogMode = if ($LogMode) { $LogMode } else { $Mode }
    Initialize-TeeLogging -LogFile $LogFile -ConsoleMode $Mode -LogMode $effectiveLogMode
}

# Track start time for history logging
$script:runStartTime = [DateTime]::UtcNow

# Show run estimation from history
$historyFile = Join-Path $PSScriptRoot ".." "logs" "test-runs.jsonl"
$estimate = Get-RunEstimate -FilePath $historyFile -FilterKey "mode" -FilterValue $Mode
$estimateStr = if ($estimate) { $estimate.Formatted } else { "" }

# Container cleanup (#2952): a run removes no test container unless asked, since other runs on this machine may be
# using them. -CleanupOnly runs the full cleanup and exits.
Import-Module (Join-Path $PSScriptRoot 'lib' 'TestContainerCleanup.psm1') -Force
$cleanupWarning = Get-CleanupParameterWarning -Bound $PSBoundParameters.ContainsKey('Cleanup') -Value $Cleanup
if ($cleanupWarning) { Write-Warning $cleanupWarning }
if ($CleanupOnly) {
    Write-Host "Cleaning up ALL test containers..." -ForegroundColor Yellow
    Invoke-FullTestContainerCleanup
    Write-Host "Container cleanup complete." -ForegroundColor Green
    exit 0
}

# Navigate to repo root
$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot

# -ProjectFilter and -ExcludeProjectFilter (#2974): one rule at every step, a regular expression matched against the
# project name. A filter that selects no project is refused here, before anything builds, naming the pattern: it used
# to build the solution for an hour and then run nothing, or run the project it meant to leave out.
Import-Module (Join-Path $PSScriptRoot 'lib' 'TestProjectSelection.psm1') -Force
$projectFilterError = Get-ProjectFilterError -ProjectPath @(Get-DeclaredTestProjectPath -RepoRoot $repoRoot) `
    -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter
if ($projectFilterError) {
    # Written, not Write-Error: this script stops on errors, and its trap re-throws a Write-Error as a bare
    # "ScriptHalted" with the message lost.
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::error::$projectFilterError" } else { Write-Host $projectFilterError -ForegroundColor Red }
    Pop-Location
    exit 1
}

# The frameworks this build targets (#2135): net11.0 day to day, net10.0 and net11.0 on a release branch.
# Directory.Build.props decides (the same branch detection the build uses), so the runner never names a
# framework: every test module built for one of these runs, and output left in bin/ by an older
# framework is never mistaken for this build's.
$script:TestFrameworks = @(((& dotnet msbuild (Join-Path $repoRoot 'Directory.Build.props') -getProperty:TargetFrameworks 2>$null) | Out-String).Trim() -split ';' |
    ForEach-Object { $_.Trim() } | Where-Object { $_ })
if ($script:TestFrameworks.Count -eq 0) {
    Write-Error "Could not read TargetFrameworks from Directory.Build.props (dotnet msbuild -getProperty)."
    exit 1
}
# -Framework narrows the run to one of them: CI runs each framework of a release build as its own job (#2427). It may
# also name a release framework the development build does not target: a test project that always targets every
# release framework (the EF Core suite, #3167) has a leg on each of them on every branch. Only projects that target
# the framework are selected for it (Test-ProjectTargetsFramework), so nothing else runs on that leg.
if ($Framework) {
    $releaseFrameworks = @(((& dotnet msbuild (Join-Path $repoRoot 'Directory.Build.props') -getProperty:WhizbangReleaseTargetFrameworks 2>$null) | Out-String).Trim() -split ';' |
        ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $knownFrameworks = @($script:TestFrameworks + $releaseFrameworks | Select-Object -Unique)
    if ($Framework -notin $knownFrameworks) {
        Exit-RefusedParameters "-Framework $Framework is not one this build or a release targets ($($knownFrameworks -join ';'))."
    }
    $script:TestFrameworks = @($Framework)
}
# Matches bin/<config>/<framework> for any framework this build targets
$script:FrameworkPattern = '(' + (($script:TestFrameworks | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')'

# The frameworks a test project was built for, out of $script:TestFrameworks. Not every project builds them all:
# the samples have their own Directory.Build.props and target net11.0 only, also in a release build. Falls back to
# the full list when nothing is built yet, so the unbuilt check and the build-first path still see the project.
function Get-BuiltTestFrameworks {
    param([string]$ProjectPath, [string]$Config)
    $projectName = [System.IO.Path]::GetFileNameWithoutExtension($ProjectPath)
    $projectDirectory = [System.IO.Path]::GetDirectoryName($ProjectPath)
    $built = @($script:TestFrameworks | Where-Object {
        Test-Path ([System.IO.Path]::Combine($projectDirectory, "bin", $Config, $_, "$projectName.dll"))
    })
    if ($built.Count -eq 0) { return $script:TestFrameworks }
    return $built
}

# Start the shared containers an integration run needs. Nothing is removed first (#2952): another run on this
# machine may be using any Whizbang test container or reaper. A stopped Service Bus emulator pair is recreated by
# its fixture, and an interrupted run's Testcontainers containers are removed by that run's reaper.
if ($includeIntegrationTests -or $onlyIntegrationTests) {
    # Docker Hub images come from the CI mirror when TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX is set, and from
    # Docker Hub otherwise (local runs). Same rule as Testcontainers and the C# fixtures (CiImages.cs).
    Import-Module (Join-Path $PSScriptRoot 'lib' 'CiImages.psm1') -Force

    # Ensure shared RabbitMQ container is running (required for RabbitMQ integration tests)
    $sharedRabbitState = docker inspect --format="{{.State.Status}}" whizbang-test-rabbitmq 2>$null
    if (-not $sharedRabbitState) {
        # Container doesn't exist - create it
        # The open files limit is the fixture's (SharedRabbitMqContainer.OPEN_FILES_LIMIT, #3458): with Docker's default a
        # broker holding a few thousand queues cannot start again.
        if (-not $useAiOutput) {
            Write-Host "Starting shared RabbitMQ container..." -ForegroundColor Yellow
        }
        docker run --detach --name whizbang-test-rabbitmq `
            -e RABBITMQ_DEFAULT_USER=guest `
            -e RABBITMQ_DEFAULT_PASS=guest `
            --publish 0:5672 `
            --publish 0:15672 `
            --ulimit nofile=65536:65536 `
            --restart no `
            (Resolve-CiImage -Image 'rabbitmq:3.13-management-alpine') 2>&1 | Out-Null
        # Wait for RabbitMQ to be ready
        Start-Sleep -Seconds 10
    } elseif ($sharedRabbitState -ne "running") {
        # Container exists but not running - start it
        if (-not $useAiOutput) {
            Write-Host "Starting stopped RabbitMQ container..." -ForegroundColor Yellow
        }
        docker start whizbang-test-rabbitmq 2>&1 | Out-Null
        Start-Sleep -Seconds 5
    }

    # Verify RabbitMQ is responding
    $portOutput = docker port whizbang-test-rabbitmq 15672 2>$null
    $mgmtPort = if ($portOutput) { ($portOutput -split "`n")[0] -replace '.*:', '' } else { $null }
    if ($mgmtPort) {
        $maxAttempts = 15
        for ($i = 1; $i -le $maxAttempts; $i++) {
            try {
                # Use .NET HttpClient for reliable cross-platform HTTP with basic auth
                $authBytes = [System.Text.Encoding]::ASCII.GetBytes("guest:guest")
                $authHeader = [Convert]::ToBase64String($authBytes)
                $headers = @{ "Authorization" = "Basic $authHeader" }
                $response = Invoke-RestMethod -Uri "http://localhost:$mgmtPort/api/overview" -Headers $headers -TimeoutSec 5 -ErrorAction Stop
                if ($response.management_version) {
                    if (-not $useAiOutput) {
                        Write-Host "RabbitMQ container ready on port $mgmtPort" -ForegroundColor Green
                    }
                    break
                }
            } catch {
                if ($i -eq $maxAttempts) {
                    Write-Warning "RabbitMQ container may not be fully ready after $maxAttempts attempts - tests will retry"
                }
                Start-Sleep -Seconds 2
            }
        }
    }

    # Ensure shared PostgreSQL container is running (shared across all test projects)
    $sharedPgState = docker inspect --format="{{.State.Status}}" whizbang-test-postgres 2>$null
    if (-not $sharedPgState) {
        if (-not $useAiOutput) {
            Write-Host "Starting shared PostgreSQL container..." -ForegroundColor Yellow
        }
        docker run --detach --name whizbang-test-postgres `
            --shm-size 1g `
            -e POSTGRES_USER=whizbang_user `
            -e POSTGRES_PASSWORD=whizbang_pass `
            -e POSTGRES_DB=whizbang_test `
            --publish 0:5432 `
            --restart no `
            (Resolve-CiImage -Image 'pgvector/pgvector:pg17') `
            -c max_connections=500 `
            -c shared_preload_libraries=pg_stat_statements 2>&1 | Out-Null
        Start-Sleep -Seconds 5
    } elseif ($sharedPgState -ne "running") {
        if (-not $useAiOutput) {
            Write-Host "Starting stopped PostgreSQL container..." -ForegroundColor Yellow
        }
        docker start whizbang-test-postgres 2>&1 | Out-Null
        Start-Sleep -Seconds 3
    }

    # Verify PostgreSQL is responding
    $portOutput = docker port whizbang-test-postgres 5432 2>$null
    $pgPort = if ($portOutput) { ($portOutput -split "`n")[0] -replace '.*:', '' } else { $null }
    if ($pgPort) {
        $maxAttempts = 15
        for ($i = 1; $i -le $maxAttempts; $i++) {
            $pgReady = docker exec whizbang-test-postgres pg_isready -U whizbang_user 2>$null
            if ($LASTEXITCODE -eq 0) {
                if (-not $useAiOutput) {
                    Write-Host "PostgreSQL container ready on port $pgPort" -ForegroundColor Green
                }
                break
            }
            if ($i -eq $maxAttempts) {
                Write-Warning "PostgreSQL container may not be fully ready after $maxAttempts attempts - tests will retry"
            }
            Start-Sleep -Seconds 2
        }
    }

    if (-not $useAiOutput) {
        Write-Host ""
    }
}

# Pulls the images the fixtures of these test projects start and Docker does not have yet, before any test runs: a test
# that waited on a container's first start could time out during the pull (#3309). A Unit run starts no container.
function Install-RunFixtureImage {
    param([string[]]$ProjectPath)
    if (-not ($includeIntegrationTests -or $onlyIntegrationTests)) { return }
    Import-Module (Join-Path $PSScriptRoot 'lib' 'TestFixtureImages.psm1')
    Install-TestFixtureImage -Image @(Get-TestFixtureImage -RepoRoot $repoRoot -ProjectPath @($ProjectPath | Sort-Object -Unique))
}

# Ctrl+C handler — kill dotnet child processes cleanly
trap {
    # Only handle pipeline-stopping exceptions (Ctrl+C) — re-throw everything else
    # so the actual error is visible, not masked by "Interrupted"
    if ($_.Exception -is [System.Management.Automation.PipelineStoppedException] -or
        $_.Exception -is [System.OperationCanceledException]) {
        Write-Host ""
        Write-Host "  ⚠️  Interrupted — stopping test processes..." -ForegroundColor Yellow
        # Kill any dotnet test processes spawned by this script
        if ($script:runStartTime) {
            Get-Process -Name "dotnet" -ErrorAction SilentlyContinue |
                Where-Object { $_.StartTime -gt $script:runStartTime } |
                ForEach-Object { try { $_.Kill($true) } catch { } }
        }
        Write-Progress -Id 2 -Activity "x" -Completed -ErrorAction SilentlyContinue
        exit 130
    }
    # Re-throw non-interrupt errors so they're visible
    throw
}

# Generate coverage report from Cobertura XML files using reportgenerator
# ==========================================================================
# Test inventory — statically counts test CASES per project without building.
# ==========================================================================
# A declared [Test] method is not the same as a test case. TUnit expands one
# method into several cases when it carries data:
#
#   [Test] alone                     -> 1 case
#   [Test] + N x [Arguments(...)]    -> N cases  (the [Test] adds none of its own)
#   [Test] + [MethodDataSource] etc. -> a row count only the run knows
#
# So the case count is (plain methods) + (total [Arguments] rows), and the
# methods backed by a runtime data source are reported separately because no
# static pass can resolve them. Reporting one blended number would be wrong in
# whichever direction the reader assumed.
#
# Source-generated files are excluded: TUnit emits a metadata class per test
# under obj/, so counting those would roughly double every figure.
function _selectFailureSignal {
    <#
    .SYNOPSIS
        Keeps the diagnostic lines from a test run's output, discarding progress noise.
    .DESCRIPTION
        TUnit prints a per-test progress line ("[+10771/x1/?0] Suite.dll - TestName (2m 03s)")
        every few seconds for the whole run. A test that fails early therefore has its failure
        block -- name, exception, assertion message -- pushed far outside any tail window by the
        thousands of progress lines that follow it, so the captured output ends up saying only
        that something failed, never what. Dropping the progress lines first keeps the failure
        block and the trailing summary, which together are what a reader actually needs.
    #>
    param([string[]]$Lines)

    $signal = @($Lines | Where-Object { $_ -notmatch '\[\+\d+/x\d+/\?\d+\]' })

    # Fall back to a plain tail if a runner ever emits nothing but progress lines, so a
    # failure is never reported with an empty body.
    if ($signal.Count -eq 0) { return @($Lines | Select-Object -Last 30) }

    if ($signal.Count -le 100) { return $signal }

    # Anchor the head on the FIRST reported failure, not on the first lines of output. Under
    # --fail-fast one real failure cancels everything still running and each cancelled test
    # prints its own OperationCanceledException block, so a tail window holds only consequences.
    # A leading window is no better: the first lines are TUnit's startup banner, which is what a
    # position-based head actually captured. The failure that explains the run is somewhere in
    # the middle, and only its content locates it.
    $firstFailure = -1
    for ($i = 0; $i -lt $signal.Count; $i++) {
        if ($signal[$i] -match '^\s*failed\s') { $firstFailure = $i; break }
    }

    $head = if ($firstFailure -ge 0) {
        $signal[$firstFailure..([Math]::Min($firstFailure + 24, $signal.Count - 1))]
    } else {
        $signal | Select-Object -First 25
    }

    $tail = @($signal | Select-Object -Last 60)
    $elided = $signal.Count - $head.Count - $tail.Count

    if ($elided -le 0) { return $signal }

    return @($head) + @("    ... $elided lines elided ...") + $tail
}


function Get-TestInventory {
    param([string]$RepoRoot, [string[]]$ProjectPaths)

    $rows = @()
    foreach ($proj in $ProjectPaths) {
        $dir = Split-Path -Parent $proj
        $sources = Get-ChildItem -Path $dir -Recurse -Filter "*.cs" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch "[\\/](obj|bin)[\\/]" -and $_.FullName -notmatch "\.whizbang" }

        $methods = 0      # declared [Test] methods
        $cases = 0        # statically resolvable cases
        $argRows = 0      # [Arguments] rows
        $runtime = 0      # methods whose case count is only known at run time

        foreach ($file in $sources) {
            $lines = @(Get-Content $file.FullName -ErrorAction SilentlyContinue)
            for ($i = 0; $i -lt $lines.Count; $i++) {
                if ($lines[$i] -notmatch '^\s*\[Test\]') { continue }
                $methods++

                # The attribute block for a method is contiguous and [Test] may sit
                # anywhere within it, so scan both directions from it.
                $rows_ = 0
                $isRuntime = $false
                for ($j = $i + 1; $j -lt $lines.Count -and $lines[$j] -match '^\s*\['; $j++) {
                    if ($lines[$j] -match '^\s*\[Arguments') { $rows_++ }
                    if ($lines[$j] -match '^\s*\[(MethodDataSource|ClassDataSource|MatrixDataSource|Matrix|Repeat)') { $isRuntime = $true }
                }
                for ($k = $i - 1; $k -ge 0 -and $lines[$k] -match '^\s*\['; $k--) {
                    if ($lines[$k] -match '^\s*\[Arguments') { $rows_++ }
                    if ($lines[$k] -match '^\s*\[(MethodDataSource|ClassDataSource|MatrixDataSource|Matrix|Repeat)') { $isRuntime = $true }
                }

                if ($isRuntime) { $runtime++ }
                if ($rows_ -gt 0) { $argRows += $rows_; $cases += $rows_ } else { $cases++ }
            }
        }

        if ($methods -gt 0) {
            $rows += [PSCustomObject]@{
                Project        = [System.IO.Path]::GetFileNameWithoutExtension($proj)
                Cases          = $cases
                Methods        = $methods
                Arguments      = $argRows
                RuntimeSources = $runtime
                Files          = @($sources).Count
            }
        }
    }
    return $rows
}

function Write-TestInventory {
    param([object[]]$Rows)

    if (-not $Rows -or @($Rows).Count -eq 0) {
        Write-Host "  No test projects matched." -ForegroundColor Yellow
        return
    }

    $totalCases   = ($Rows | Measure-Object -Property Cases -Sum).Sum
    $totalMethods = ($Rows | Measure-Object -Property Methods -Sum).Sum
    $totalArgs    = ($Rows | Measure-Object -Property Arguments -Sum).Sum
    $totalRuntime = ($Rows | Measure-Object -Property RuntimeSources -Sum).Sum
    $totalFiles   = ($Rows | Measure-Object -Property Files -Sum).Sum

    Write-Host ""
    Write-Host "  Test cases by project ($(@($Rows).Count) projects)" -ForegroundColor Cyan
    foreach ($row in ($Rows | Sort-Object Cases -Descending)) {
        $expanded = if ($row.Cases -ne $row.Methods) { " ($($row.Methods) methods)" } else { "" }
        $rt = if ($row.RuntimeSources -gt 0) { " +$($row.RuntimeSources) runtime" } else { "" }
        Write-Host ("    {0,-50} {1,6}{2}{3}" -f $row.Project, $row.Cases, $expanded, $rt) -ForegroundColor Gray
    }
    Write-Host ""
    Write-Host ("    {0,-50} {1,6}" -f "TEST CASES (static)", $totalCases) -ForegroundColor Green
    Write-Host ("    {0,-50} {1,6}" -f "  from declared [Test] methods", $totalMethods) -ForegroundColor Gray
    Write-Host ("    {0,-50} {1,6}" -f "  expanded from [Arguments] rows", $totalArgs) -ForegroundColor Gray
    Write-Host ("    {0,-50} {1,6}" -f "Across source files", $totalFiles) -ForegroundColor Gray
    if ($totalRuntime -gt 0) {
        Write-Host ""
        Write-Host "    $totalRuntime method(s) use a runtime data source ([MethodDataSource] /" -ForegroundColor Yellow
        Write-Host "    [ClassDataSource] / [Matrix] / [Repeat]) and are counted as 1 case each here." -ForegroundColor Yellow
        Write-Host "    Their real row count is only known once the suite runs, so TEST CASES is a" -ForegroundColor Yellow
        Write-Host "    lower bound by however many rows those $totalRuntime yield." -ForegroundColor Yellow
    }
}

# -CountTests: a static inventory only. No build, no restore, no test run — the
# whole point is answering "how many test cases does this repo have" in seconds,
# so it must exit before any of the machinery below it starts.
if ($CountTests) {
    Write-Host ""
    Write-Host "Counting test cases (static source scan, no build)..." -ForegroundColor Cyan

    $countScope = @()
    $countScope += Get-ChildItem -Path "$repoRoot/tests" -Recurse -Filter "*.csproj" -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notmatch "AppHost" } | ForEach-Object { $_.FullName }
    $countScope += Get-ChildItem -Path "$repoRoot/samples" -Recurse -Filter "*.Tests.csproj" -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -notmatch "AppHost" } | ForEach-Object { $_.FullName }
    $countScope = @($countScope | Where-Object { Test-TestProjectSelected -Path $_ -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter })

    Write-TestInventory -Rows (Get-TestInventory -RepoRoot $repoRoot -ProjectPaths $countScope)
    Write-Host ""
    exit 0
}

# Returns hashtable with CoveragePct, TotalLines, TotalCovered, HtmlReport
function Invoke-CoverageReport {
    param(
        [string]$RepoRoot,
        [array]$CoberturaFiles,
        [bool]$RunWasPartial = $false
    )

    $reportDir = Join-Path $RepoRoot "coverage-report"
    $reports = ($CoberturaFiles | ForEach-Object { $_.FullName }) -join ";"

    # reportgenerator writes into the target directory without clearing it, so a per-class page
    # for a class that no longer appears in the run survives from whichever run last emitted it.
    # Those pages sit beside a freshly written Summary.txt looking equally current, and the ones
    # that persist longest are the generated files the -filefilters below now exclude -- so the
    # report kept months-old pages showing tens of thousands of uncovered generated lines that
    # the summary itself no longer counted. Anything reading the per-class pages as a worklist
    # is then ranking files that are not in the measurement at all.
    if (Test-Path $reportDir) {
        Remove-Item (Join-Path $reportDir "*") -Recurse -Force -ErrorAction SilentlyContinue
    }

    # Generate HTML, TextSummary, and JsonSummary reports.
    # reportgenerator handles all heavy Cobertura XML parsing natively (much faster than PowerShell).
    #
    # -filefilters excludes Whizbang source-generator output from the rendered
    # report so the summary reflects only hand-written production code:
    #   - *.g.cs                 — Roslyn source-generator output
    #   - *.Generated.cs         — hand-emitted generated files (e.g., WhizbangBanner.Generated.cs)
    #   - */.whizbang-generated/*— per-project generator output directory
    # The underlying cobertura XMLs still include those lines, so external
    # consumers (Sonar, Codecov) see the raw numbers until generator emitters
    # are tagged with [System.CodeDom.Compiler.GeneratedCodeAttribute].
    $fileFilters = '-filefilters:-*.g.cs;-*.Generated.cs;-*/.whizbang-generated/*'
    reportgenerator "-reports:$reports" "-targetdir:$reportDir" "-reporttypes:Html;TextSummary;JsonSummary" $fileFilters 2>&1 | Out-Null

    # Read coverage totals from TextSummary (instant — no XML parsing needed)
    $summaryFile = Join-Path $reportDir "Summary.txt"
    $totalLines = 0
    $totalCovered = 0
    $coveragePct = 0
    if (Test-Path $summaryFile) {
        $summaryText = Get-Content $summaryFile -Raw
        if ($summaryText -match "Line coverage:\s+([\d.]+)%") { $coveragePct = [double]$Matches[1] }
        if ($summaryText -match "Covered lines:\s+(\d+)") { $totalCovered = [int]$Matches[1] }
        if ($summaryText -match "Coverable lines:\s+(\d+)") { $totalLines = [int]$Matches[1] }
    }

    Write-Host ""
    Write-Host "=====================================" -ForegroundColor Cyan
    Write-Host "  Code Coverage: $coveragePct% ($totalCovered / $totalLines lines)" -ForegroundColor $(if ($coveragePct -ge 100) { "Green" } elseif ($coveragePct -ge 80) { "Yellow" } else { "Red" })

    # Partial means lines LEFT THE DENOMINATOR, not merely that some test failed. A project whose
    # tests all ran and reported failures still measured every one of its lines, so its number is
    # comparable and saying otherwise trains the reader to ignore the banner. What is not
    # comparable is a project cut short -- killed by stall/hang detection, or cancelled by
    # fail-fast -- whose truncated cobertura is dropped before the merge. The percentage is then
    # computed over whatever survived, and nothing about its format says so.
    if ($RunWasPartial) {
        Write-Host "  PARTIAL RUN — not comparable to a complete one." -ForegroundColor Red
        Write-Host "  Projects failed or were skipped, so their lines are absent from both" -ForegroundColor Red
        Write-Host "  the covered count and the total. Fix the failure and re-measure." -ForegroundColor Red
    }

    Write-Host "=====================================" -ForegroundColor Cyan

    # Show classes below 100% coverage.
    #
    # Read from Summary.txt, not Summary.json: this reportgenerator's JsonSummary
    # reports "classes" as an integer count per assembly, not an array of class
    # objects. The old traversal walked `$assembly.classes` as a collection and
    # dereferenced `.coverage` on an int, which under `Set-StrictMode -Version Latest`
    # throws PropertyNotFoundException -- caught by the script-level trap and surfaced
    # as a bare "ScriptHalted" pointing at the trap instead of at this block. The
    # effect was that the whole worklist silently never printed, even on a green run.
    #
    # Summary.txt lists each assembly at column 0 and its classes indented two spaces,
    # each followed by a right-aligned percentage.
    $textSummaryFile = Join-Path $reportDir "Summary.txt"
    if (Test-Path $textSummaryFile) {
        $classesBelow100 = @()
        foreach ($line in (Get-Content $textSummaryFile)) {
            # "  Some.Namespace.ClassName                    83.3%"
            if ($line -match '^\s{2}(\S.*?)\s+([\d.]+)%\s*$') {
                $className = $Matches[1].Trim()
                $pct = [double]$Matches[2]
                if ($pct -lt 100 -and $className -notmatch 'Tests?\.') {
                    $classesBelow100 += [PSCustomObject]@{ Name = $className; Coverage = $pct }
                }
            }
        }

        if ($classesBelow100.Count -gt 0) {
            Write-Host ""
            Write-Host "Classes below 100% coverage ($($classesBelow100.Count)), worst first:" -ForegroundColor Yellow
            foreach ($cls in ($classesBelow100 | Sort-Object Coverage)) {
                Write-Host ("  {0,6:N1}%  {1}" -f $cls.Coverage, $cls.Name) -ForegroundColor Yellow
            }
        }
    }

    $htmlReport = Join-Path $reportDir "index.html"
    Write-Host ""
    Write-Host "HTML report: $htmlReport" -ForegroundColor Cyan

    return @{
        CoveragePct  = $coveragePct
        TotalLines   = $totalLines
        TotalCovered = $totalCovered
        HtmlReport   = $htmlReport
    }
}

# Read by the finally block below, so set before anything in the try can exit: a run that exits early
# (no test assemblies found) otherwise halts there under strict mode, and the halt hides its own error.
$failFastTriggered = $false
$script:moduleResultsRoot = $null
$script:testModulePaths = @()
$script:stalledTestReportEnvironment = @{}
try {
    # Determine parallel level
    $MaxParallel = Get-TestModuleParallelism -Mode $Mode -Frameworks $script:TestFrameworks -Requested $MaxParallel -ProcessorCount ([Environment]::ProcessorCount)

    # Branded header (suppressed when called from Run-PR.ps1)
    if (-not $NoHeader) {
        $headerParams = @{ Mode = $Mode; Parallel = "$MaxParallel" }
        if ($Coverage) { $headerParams["Coverage"] = "On" }
        if ($FailFast) { $headerParams["FailFast"] = "On" }
        if ($ProjectFilter) { $headerParams["ProjectFilter"] = $ProjectFilter }
        if ($Tag) { $headerParams["Tag"] = $Tag }
        if ($Fast) { $headerParams["Fast"] = "On" }

        # Build detail lines for the config box
        $details = @()
        $details += "Test Types: $($selectedTestTypes -join ', ')"
        if ($TestFilter) { $details += "Test Filter: $TestFilter" }
        if ($NoBuild) { $details += "Skipping build (using pre-built artifacts)" }

        Write-WhizbangHeader -ScriptName "Test Runner" -Params $headerParams -Estimate $estimateStr -Details $details
        [Console]::Out.Flush()
    }

    # Progress bar updater — called from periodic progress checkpoints
    # Updates parent progress bars (timing overall + timing step) when running under Run-PR
    $script:parentEpochStart = if ($ParentStartTime -gt 0) { [DateTimeOffset]::FromUnixTimeSeconds([long]$ParentStartTime).UtcDateTime } else { $null }
    function Update-ParentProgress {
        if (-not $script:parentEpochStart -or $ParentTotalEstSec -le 0) { return }

        $elapsed = ([DateTime]::UtcNow - $script:parentEpochStart).TotalSeconds

        # Id 0: Overall step progress
        if ($ParentTotalSteps -gt 0) {
            $stepPct = [math]::Round(($ParentStepNumber / $ParentTotalSteps) * 100)
            Write-Progress -Id 0 -Activity "Preparing PR" -Status "Step ${ParentStepNumber}/${ParentTotalSteps}: $Mode Tests" -PercentComplete $stepPct
        }

        # Id 1: Total elapsed vs remaining
        $timePct = [math]::Min(100, [math]::Round(($elapsed / $ParentTotalEstSec) * 100))
        $remaining = [math]::Max(0, $ParentTotalEstSec - $elapsed)
        Write-Progress -Id 1 -ParentId 0 -Activity "Total: $(Format-Duration -Seconds $elapsed) elapsed" -Status "~$(Format-Duration -Seconds $remaining) remaining" -PercentComplete $timePct

        # Id 3: Step elapsed vs remaining
        if ($StepEstSec -gt 0) {
            $stepElapsed = ([DateTime]::UtcNow - $script:runStartTime).TotalSeconds
            $stepTimePct = [math]::Min(100, [math]::Round(($stepElapsed / $StepEstSec) * 100))
            $stepRemain = [math]::Max(0, $StepEstSec - $stepElapsed)
            Write-Progress -Id 3 -ParentId 0 -Activity "$Mode Tests: $(Format-Duration -Seconds $stepElapsed) elapsed" -Status "~$(Format-Duration -Seconds $stepRemain) remaining" -PercentComplete $stepTimePct
        }
    }

    # Indentation: when called as child from Run-PR.ps1, indent all output to align
    # under the "▶" step indicators. Override Write-Host with an indented wrapper.
    if ($NoHeader) {
        function script:Write-IndentedHost {
            param(
                [Parameter(Position = 0)] [string]$Object = "",
                [string]$ForegroundColor = "",
                [switch]$NoNewline
            )
            $params = @{}
            if ($ForegroundColor) { $params["ForegroundColor"] = $ForegroundColor }
            if ($NoNewline) { $params["NoNewline"] = $true }
            Microsoft.PowerShell.Utility\Write-Host "    ${Object}" @params
        }
        Set-Alias -Name Write-Host -Value Write-IndentedHost -Scope Script
    }

    # The new-code coverage gate counts the reports collected since this (scripts/lib/RunCoverageReports.psm1, #3235).
    if ($Coverage -or $ModuleCoverage) { Write-CoverageRunStart -RepoRoot $repoRoot -StartedUtc $script:runStartTime }

    # Build the dotnet test command
    $testArgs = @("test")

    # Add parallel execution
    $testArgs += "--max-parallel-test-modules"
    $testArgs += $MaxParallel.ToString()

    # Add verbosity if requested
    if ($VerboseOutput) {
        $testArgs += "--verbosity"
        $testArgs += "normal"
    } else {
        $testArgs += "--verbosity"
        $testArgs += "minimal"
    }

    # Add fail-fast if requested (stops on first failure)
    if ($FailFast) {
        $testArgs += "--fail-fast"
    }

    # Add no-build if requested (use pre-built artifacts)
    if ($NoBuild) {
        $testArgs += "--no-build"
    }

    # Emit TRX result files (used by CI to publish live test status to the docs site)
    if ($ReportTrx) {
        $testArgs += "--report-trx"
    }

    # Per-module coverage inside the normal run (CI). `dotnet test` forwards these to every test
    # module, and each one collects with MTP's dynamic collector, which records conditions as well
    # as lines; the statically instrumented assemblies CI used before recorded lines only, so every
    # report claimed branch-rate 1 with nothing behind it. Each module writes <guid>.cobertura.xml
    # to its own bin/<config>/<framework>/TestResults, which is the path the CI upload globs. The
    # collector instruments in memory, inside the test process: nothing on disk is rewritten.
    # Every test project must reference Microsoft.Testing.Extensions.CodeCoverage, or its module
    # rejects --coverage as an unknown option.
    #
    # Each module also writes the binary <guid>.coverage beside its Cobertura report. A Cobertura line
    # records how many outcomes its process took, not which, so merging per-process reports cannot
    # tell one outcome taken twice from two different outcomes; the binary report records every
    # block's hit, and the quality gate unions those across processes (Find-UncoveredNewLines.ps1,
    # Merge-BlockCoverage).
    if ($ModuleCoverage) {
        $testArgs += "--coverage"
        $testArgs += "--coverage-output-format"
        $testArgs += "cobertura,coverage"
        $testArgs += "--coverage-settings"
        $testArgs += (Join-Path $repoRoot "codecoverage.config")
    }

    # The platform's hang dump for every test module (#2402). After HangDumpTimeout with no test activity a module
    # dumps itself, names the tests still running and is killed, so a hang fails here with a dump to upload instead
    # of holding the run until the job's own limit cancels it, which writes nothing.
    if ($HangDumpTimeout) {
        $testArgs += "--hangdump"
        $testArgs += "--hangdump-timeout"
        $testArgs += $HangDumpTimeout
    }

    # The platform's crash dump for every test module (#2446). A module whose process the runtime kills writes
    # <module>_<pid>_crash.dmp to TestResults, where the suites upload it from; without it a crash leaves only an exit
    # code. It works beside --coverage and --hangdump (TestSuiteCrashDump.Tests.ps1).
    if ($CrashDumpType) {
        $testArgs += "--crashdump"
        $testArgs += "--crashdump-type"
        $testArgs += $CrashDumpType
    }

    # Coverage mode: Run projects in parallel with unique output paths per project
    # Each project writes coverage to its own directory to avoid collisions
    if ($Coverage) {
        if (-not $useAiOutput) {
            Write-Host "Coverage mode: Parallel execution with unique output paths" -ForegroundColor Yellow
        } else {
            Write-Host "Coverage mode: Parallel execution (max $MaxParallel)" -ForegroundColor Gray
        }

        # Discover test projects
        $testProjectPaths = @()

        # Get tests from main tests/ directory
        $testProjectPaths += Get-ChildItem -Path "$repoRoot/tests" -Recurse -Filter "*.csproj" -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notmatch "AppHost" } |
            ForEach-Object { $_.FullName }

        # Get tests from samples directory
        $testProjectPaths += Get-ChildItem -Path "$repoRoot/samples" -Recurse -Filter "*.Tests.csproj" -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notmatch "AppHost" } |
            ForEach-Object { $_.FullName }

        # Apply the project filters, by project name (#2974)
        $testProjectPaths = @($testProjectPaths | Where-Object { Test-TestProjectSelected -Path $_ -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter })

        # Select by the declared <WhizbangTestType>, exactly as discovery does below. This used to match
        # project NAMES ("Integration.Tests", "Postgres.Tests"), which ran every Component, Soak and
        # Benchmark project and every untyped .csproj under tests/ as a unit test.
        $testProjectPaths = @($testProjectPaths | Where-Object {
            $content = Get-Content $_ -Raw -ErrorAction SilentlyContinue
            $content -match '<WhizbangTestType>\s*(\w+)\s*</WhizbangTestType>' -and $Matches[1] -in $selectedTestTypes
        })

        # Apply Tag filter if specified (coverage mode)
        if ($Tag) {
            $testProjectPaths = @($testProjectPaths | Where-Object {
                $csprojPath = $_
                $tags = @()
                if (Test-Path $csprojPath) {
                    $content = Get-Content $csprojPath -Raw
                    if ($content -match '<WhizbangTestTags>([^<]+)</WhizbangTestTags>') {
                        $tags = $matches[1] -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' }
                    }
                }
                $tags -contains $Tag
            })
        }

        if ($testProjectPaths.Count -eq 0) {
            Write-Warning "No test projects found matching filters."
            exit 1
        }

        # Separate integration tests (sequential due to shared containers) from the rest (parallel)
        $isIntegrationProject = { (Get-Content $args[0] -Raw -ErrorAction SilentlyContinue) -match '<WhizbangTestType>\s*Integration\s*</WhizbangTestType>' }
        $unitTestProjects = @($testProjectPaths | Where-Object { -not (& $isIntegrationProject $_) })
        $integrationTestProjects = @($testProjectPaths | Where-Object { & $isIntegrationProject $_ })

        if (-not $useAiOutput) {
            Write-Host "Discovered $($unitTestProjects.Count) unit test projects (parallel)" -ForegroundColor Gray
            Write-Host "Discovered $($integrationTestProjects.Count) integration test projects (sequential)" -ForegroundColor Gray
        } else {
            Write-Host "Unit tests: $($unitTestProjects.Count) (parallel), Integration tests: $($integrationTestProjects.Count) (sequential)" -ForegroundColor Gray
        }

        Install-RunFixtureImage -ProjectPath $integrationTestProjects

        # Helper function to run a single test project with coverage
        # Extract test counts from dotnet test output (summary lines or progress indicators)
        function Get-TestCountsFromOutput {
            param([string]$FullOutput)
            $passed = 0; $failed = 0; $skipped = 0
            $foundSummary = $false
            foreach ($line in ($FullOutput -split "`n")) {
                $l = $line.Trim()
                # Authoritative: TUnit summary lines (e.g., "succeeded: 6534")
                if ($l -match "^\s*succeeded:\s+(\d+)\s*$") { $passed = [int]$Matches[1]; $foundSummary = $true }
                if ($l -match "^\s*failed:\s+(\d+)\s*$") { $failed = [int]$Matches[1]; $foundSummary = $true }
                if ($l -match "^\s*skipped:\s+(\d+)\s*$") { $skipped = [int]$Matches[1]; $foundSummary = $true }
            }
            # Fallback: if no summary lines, extract from last progress indicator [+N/xN/?N]
            if (-not $foundSummary) {
                $progressMatches = [regex]::Matches($FullOutput, '\[\+(\d+)/x(\d+)/\?(\d+)\]')
                if ($progressMatches.Count -gt 0) {
                    $last = $progressMatches[$progressMatches.Count - 1]
                    $passed = [int]$last.Groups[1].Value
                    $failed = [int]$last.Groups[2].Value
                    $skipped = [int]$last.Groups[3].Value
                }
            }
            return @{ Passed = $passed; Failed = $failed; Skipped = $skipped }
        }

        function Invoke-TestWithCoverage {
            param([string]$ProjectPath, [string]$Framework, [string]$Config, [string]$Filter, [bool]$FailFastEnabled)

            $projName = [System.IO.Path]::GetFileNameWithoutExtension($ProjectPath)
            $projDir = [System.IO.Path]::GetDirectoryName($ProjectPath)

            # On Linux/macOS, set execute permission
            if ($IsLinux -or $IsMacOS) {
                $testExe = Join-Path $projDir "bin" $Config $Framework $projName
                if (Test-Path $testExe) { chmod +x $testExe 2>$null }
            }

            $coverageSettingsPath = Join-Path $repoRoot "codecoverage.config"
            $testArgs = @("run", "--project", $ProjectPath, "--framework", $Framework, "--configuration", $Config, "--no-build", "--", "--coverage", "--coverage-output-format", "cobertura", "--coverage-settings", $coverageSettingsPath)
            if ($Filter) { $testArgs += "--treenode-filter"; $testArgs += "/*/*/*/*$Filter*" }
            if ($FailFastEnabled) { $testArgs += "--fail-fast" }
            if ($ReportTrx) { $testArgs += "--report-trx" }

            $outFile = [System.IO.Path]::GetTempFileName()
            $errFile = [System.IO.Path]::GetTempFileName()
            $proc = Start-Process -FilePath "dotnet" -ArgumentList ($testArgs -join " ") -WorkingDirectory $projDir -NoNewWindow -PassThru -RedirectStandardOutput $outFile -RedirectStandardError $errFile
            while (-not $proc.HasExited) {
                Update-ParentProgress
                Start-Sleep -Milliseconds 2000
            }
            $proc.WaitForExit()
            $output = (Get-Content $outFile -Raw) + (Get-Content $errFile -Raw)
            Remove-Item $outFile, $errFile -ErrorAction SilentlyContinue
            # Parse test counts from full output before truncating
            $counts = Get-TestCountsFromOutput -FullOutput $output
            $crashLines = @(Select-TestProcessCrashLine -Line ($output -split "`n"))
            $outputFile = if ($proc.ExitCode -ne 0 -or $crashLines.Count -gt 0) {
                Save-FailedTestOutput -Directory (Join-Path $projDir "bin" $Config $Framework "TestResults") -Name $projName -Output $output
            }
            return [PSCustomObject]@{
                ProjectName = if ($script:TestFrameworks.Count -gt 1) { "$projName ($Framework)" } else { $projName }
                ExitCode = $proc.ExitCode
                # From the full output, before it is cut down to the failure signal (#2231).
                CrashLines = $crashLines
                OutputFile = $outputFile
                Output = (_selectFailureSignal ($output -split "`n")) -join "`n"
                TestsPassed = $counts.Passed
                TestsFailed = $counts.Failed
                TestsSkipped = $counts.Skipped
            }
        }

        $results = [System.Collections.Concurrent.ConcurrentBag[PSCustomObject]]::new()
        $failFastTriggered = $false
        $startTime = Get-Date

        # Pre-build: Build all test projects first to avoid race conditions in parallel execution
        # This ensures all dependencies are built before running tests in parallel with --no-build
        # Skip if -NoBuild is specified (artifacts are pre-built, e.g., in CI)
        if (-not $NoBuild) {
            $allProjectsToBuild = $unitTestProjects + $integrationTestProjects
            Write-Host "Building $($allProjectsToBuild.Count) test projects..." -ForegroundColor Gray
            $buildFailed = $false
            foreach ($projectPath in $allProjectsToBuild) {
                $projectName = [System.IO.Path]::GetFileNameWithoutExtension($projectPath)
                $buildOutput = & dotnet build $projectPath --configuration $Configuration @fastBuildArgs 2>&1
                if ($LASTEXITCODE -ne 0) {
                    Write-Host "Build failed for $projectName`:" -ForegroundColor Red
                    $buildOutput | Select-Object -Last 20 | ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }
                    $buildFailed = $true
                    break
                }
            }
            if ($buildFailed) {
                exit 1
            }
            Write-Host "Build succeeded." -ForegroundColor Gray
        } else {
            Write-Host "Skipping build (-NoBuild specified, using pre-built artifacts)..." -ForegroundColor Gray
        }

        # Phase 1: Run unit tests in parallel
        if ($unitTestProjects.Count -gt 0) {
            Write-Host "Running $($unitTestProjects.Count) unit test projects in parallel (max $MaxParallel)..." -ForegroundColor Cyan

            # Start a background thread to keep progress bars alive during ForEach-Object -Parallel
            $progressCts = [System.Threading.CancellationTokenSource]::new()
            $progressToken = $progressCts.Token
            $parentEpochStartCopy = $script:parentEpochStart
            $parentTotalEstSecCopy = $ParentTotalEstSec
            $parentStepNumberCopy = $ParentStepNumber
            $parentTotalStepsCopy = $ParentTotalSteps
            $stepEstSecCopy = $StepEstSec
            $runStartTimeCopy = $script:runStartTime
            $modeCopy = $Mode
            $progressThread = [System.Threading.Tasks.Task]::Run([Action]{
                while (-not $progressToken.IsCancellationRequested) {
                    try {
                        if ($parentEpochStartCopy -and $parentTotalEstSecCopy -gt 0) {
                            $elapsed = ([DateTime]::UtcNow - $parentEpochStartCopy).TotalSeconds
                            if ($parentTotalStepsCopy -gt 0) {
                                $stepPct = [math]::Round(($parentStepNumberCopy / $parentTotalStepsCopy) * 100)
                                Write-Progress -Id 0 -Activity "Preparing PR" -Status "Step ${parentStepNumberCopy}/${parentTotalStepsCopy}: $modeCopy Tests" -PercentComplete $stepPct
                            }
                            $timePct = [math]::Min(100, [math]::Round(($elapsed / $parentTotalEstSecCopy) * 100))
                            $remaining = [math]::Max(0, $parentTotalEstSecCopy - $elapsed)
                            $remMin = [math]::Floor($remaining / 60); $remSec = [math]::Floor($remaining % 60)
                            $elapMin = [math]::Floor($elapsed / 60); $elapSec = [math]::Floor($elapsed % 60)
                            Write-Progress -Id 1 -ParentId 0 -Activity "Total: ${elapMin}m ${elapSec}s elapsed" -Status "~${remMin}m ${remSec}s remaining" -PercentComplete $timePct
                            if ($stepEstSecCopy -gt 0) {
                                $stepElapsed = ([DateTime]::UtcNow - $runStartTimeCopy).TotalSeconds
                                $stepTimePct = [math]::Min(100, [math]::Round(($stepElapsed / $stepEstSecCopy) * 100))
                                $stepRemain = [math]::Max(0, $stepEstSecCopy - $stepElapsed)
                                $srMin = [math]::Floor($stepRemain / 60); $srSec = [math]::Floor($stepRemain % 60)
                                $seMin = [math]::Floor($stepElapsed / 60); $seSec = [math]::Floor($stepElapsed % 60)
                                Write-Progress -Id 3 -ParentId 0 -Activity "$modeCopy Tests: ${seMin}m ${seSec}s elapsed" -Status "~${srMin}m ${srSec}s remaining" -PercentComplete $stepTimePct
                            }
                        }
                    } catch { }
                    [System.Threading.Thread]::Sleep(2000)
                }
            })

            try {
                $unitTestRuns = @(foreach ($unitProject in $unitTestProjects) {
                    foreach ($framework in (Get-BuiltTestFrameworks -ProjectPath $unitProject -Config $Configuration)) { [PSCustomObject]@{ Path = $unitProject; Framework = $framework } }
                })
                $multipleFrameworks = $script:TestFrameworks.Count -gt 1
                $unitTestRuns | ForEach-Object -ThrottleLimit $MaxParallel -Parallel {
                    $projectPath = $_.Path
                    $framework = $_.Framework
                    $projectName = [System.IO.Path]::GetFileNameWithoutExtension($projectPath)
                    $runName = if ($using:multipleFrameworks) { "$projectName ($framework)" } else { $projectName }
                    $projectDir = [System.IO.Path]::GetDirectoryName($projectPath)
                    $config = $using:Configuration
                    $testFilter = $using:TestFilter
                    $failFast = $using:FailFast
                    $reportTrx = $using:ReportTrx
                    $resultsBag = $using:results
                    $coverageSettingsPath = Join-Path $using:repoRoot "codecoverage.config"
                    # A parallel runspace sees none of the script's functions or modules; these it needs.
                    Import-Module $using:testRunVerdictModule -Force
                    Import-Module $using:failedTestOutputModule -Force

                    if ($IsLinux -or $IsMacOS) {
                        $testExe = Join-Path $projectDir "bin" $config $framework $projectName
                        if (Test-Path $testExe) { chmod +x $testExe 2>$null }
                    }

                    $projectArgs = @("run", "--project", $projectPath, "--framework", $framework, "--configuration", $config, "--no-build", "--", "--coverage", "--coverage-output-format", "cobertura", "--coverage-settings", $coverageSettingsPath)
                    if ($testFilter) { $projectArgs += "--treenode-filter"; $projectArgs += "/*/*/*/*$testFilter*" }
                    if ($failFast) { $projectArgs += "--fail-fast" }
                    if ($reportTrx) { $projectArgs += "--report-trx" }

                    $output = & dotnet @projectArgs 2>&1
                    $fullOutput = ($output | Out-String)
                    # Parse test counts from full output (inline — can't call script functions from parallel runspace)
                    $tPassed = 0; $tFailed = 0; $tSkipped = 0; $foundSummary = $false
                    foreach ($line in ($fullOutput -split "`n")) {
                        $l = $line.Trim()
                        if ($l -match "^\s*succeeded:\s+(\d+)\s*$") { $tPassed = [int]$Matches[1]; $foundSummary = $true }
                        if ($l -match "^\s*failed:\s+(\d+)\s*$") { $tFailed = [int]$Matches[1]; $foundSummary = $true }
                        if ($l -match "^\s*skipped:\s+(\d+)\s*$") { $tSkipped = [int]$Matches[1]; $foundSummary = $true }
                    }
                    if (-not $foundSummary) {
                        $progressMatches = [regex]::Matches($fullOutput, '\[\+(\d+)/x(\d+)/\?(\d+)\]')
                        if ($progressMatches.Count -gt 0) {
                            $last = $progressMatches[$progressMatches.Count - 1]
                            $tPassed = [int]$last.Groups[1].Value
                            $tFailed = [int]$last.Groups[2].Value
                            $tSkipped = [int]$last.Groups[3].Value
                        }
                    }
                    # Drop TUnit's per-test progress lines before storing the output: they are
                    # emitted every few seconds for the whole run, so a tail window would evict
                    # the failure block of a test that failed early and report only that
                    # something failed, never what.
                    $outText = @($output | ForEach-Object { $_.ToString() })
                    $failureSignal = @($outText | Where-Object { $_ -notmatch '\[\+\d+/x\d+/\?\d+\]' })
                    if ($failureSignal.Count -eq 0) {
                        $failureSignal = @($outText | Select-Object -Last 30)
                    } elseif ($failureSignal.Count -gt 100) {
                        # Anchor the head on the first reported failure. A position-based head
                        # captures TUnit's startup banner; a tail-only window captures only the
                        # cancellation storm that the real failure set off.
                        $firstFailure = -1
                        for ($i = 0; $i -lt $failureSignal.Count; $i++) {
                            if ($failureSignal[$i] -match '^\s*failed\s') { $firstFailure = $i; break }
                        }
                        $head = if ($firstFailure -ge 0) {
                            $failureSignal[$firstFailure..([Math]::Min($firstFailure + 24, $failureSignal.Count - 1))]
                        } else {
                            $failureSignal | Select-Object -First 25
                        }
                        $tail = @($failureSignal | Select-Object -Last 60)
                        $elided = $failureSignal.Count - $head.Count - $tail.Count
                        if ($elided -gt 0) {
                            $failureSignal = @($head) + @("    ... $elided lines elided ...") + $tail
                        }
                    }

                    $exitCode = $LASTEXITCODE
                    $crashLines = @(Select-TestProcessCrashLine -Line ($fullOutput -split "`n"))
                    $outputFile = if ($exitCode -ne 0 -or $crashLines.Count -gt 0) {
                        Save-FailedTestOutput -Directory (Join-Path $projectDir "bin" $config $framework "TestResults") -Name $projectName -Output $fullOutput
                    }
                    $resultsBag.Add([PSCustomObject]@{
                        ProjectName = $runName
                        ExitCode = $exitCode
                        # From the full output, before it is cut down to the failure signal (#2231).
                        CrashLines = $crashLines
                        OutputFile = $outputFile
                        Output = $failureSignal -join "`n"
                        TestsPassed = $tPassed
                        TestsFailed = $tFailed
                        TestsSkipped = $tSkipped
                    })
                }
            } finally {
                $progressCts.Cancel()
                try { $progressThread.Wait(5000) } catch { }
                $progressCts.Dispose()
            }
        }

        # Phase 2: Run integration tests sequentially (shared container resources)
        if ($integrationTestProjects.Count -gt 0 -and -not $failFastTriggered) {
            Write-Host "Running $($integrationTestProjects.Count) integration test projects sequentially..." -ForegroundColor Cyan

            :integrationRuns foreach ($projectPath in $integrationTestProjects) {
                $projectName = [System.IO.Path]::GetFileNameWithoutExtension($projectPath)
                foreach ($framework in (Get-BuiltTestFrameworks -ProjectPath $projectPath -Config $Configuration)) {
                    Write-Host "  Testing: $projectName ($framework)" -ForegroundColor Gray

                    $result = Invoke-TestWithCoverage -ProjectPath $projectPath -Framework $framework -Config $Configuration -Filter $TestFilter -FailFastEnabled $FailFast
                    $results.Add($result)

                    if ($result.ExitCode -ne 0 -and $FailFast) {
                        $failFastTriggered = $true
                        Write-Host "  Stopping due to -FailFast" -ForegroundColor Red
                        break integrationRuns
                    }
                }
            }
        }

        # Complete sub-progress bar
        $totalTestProjects = $unitTestProjects.Count + $integrationTestProjects.Count
        if ($NoHeader) {
            Write-Progress -Id 2 -ParentId 0 -Activity "Running Tests" -Completed
        }

        # Aggregate results
        $totalProjectsPassed = 0
        $totalProjectsFailed = 0
        $totalTestsPassed = 0
        $totalTestsFailed = 0
        $totalTestsSkipped = 0
        $failedProjects = @()
        $truncatedProjects = @()

        $resultIndex = 0
        foreach ($result in $results) {
            $resultIndex++
            if ($NoHeader) {
                $pct = [math]::Round(($resultIndex / $totalTestProjects) * 100)
                Write-Progress -Id 2 -ParentId 0 -Activity "Test Results" -Status "${resultIndex}/${totalTestProjects}: $($result.ProjectName)" -PercentComplete $pct
            }

            # Accumulate test counts from parsed output
            $totalTestsPassed += if ($result.PSObject.Properties['TestsPassed']) { $result.TestsPassed } else { 0 }
            $totalTestsFailed += if ($result.PSObject.Properties['TestsFailed']) { $result.TestsFailed } else { 0 }
            $totalTestsSkipped += if ($result.PSObject.Properties['TestsSkipped']) { $result.TestsSkipped } else { 0 }

            # A crashed test process (#2231) failed whatever its exit code said, and was cut short.
            $crashed = $result.ExitCode -eq 7 -or @($result.CrashLines).Count -gt 0
            if ($result.ExitCode -eq 0 -and -not $crashed) {
                $totalProjectsPassed++
                if ($useAiOutput) {
                    Write-Host "  ✓ $($result.ProjectName) passed" -ForegroundColor Green
                }
            } else {
                $totalProjectsFailed++
                $failedProjects += "$($result.ProjectName) (full output: $($result.OutputFile))"
                # A project whose tests all ran and merely reported failures still produced a
                # COMPLETE cobertura, and dropping it would discard real coverage. Only a project
                # that was cut short mid-run produces a truncated one. Exit code 143 is the
                # SIGTERM from this script's own stall/hang Kill($true); under fail-fast any
                # failure also cancels the rest of that project's run; and a crashed test process
                # (exit code 7, or a crash line in its output) never ran the tests after the crash.
                if ($result.ExitCode -eq 143 -or $FailFast -or $crashed) {
                    $truncatedProjects += $result.ProjectName
                }
                if ($crashed) {
                    $reason = if (@($result.CrashLines).Count -gt 0) { @($result.CrashLines) -join '; ' } else { "exit code $($result.ExitCode)" }
                    Write-Host "  TEST PROCESS CRASHED: $($result.ProjectName): $reason" -ForegroundColor Red
                }
                if ($useAiOutput) {
                    Write-Host "  ✗ $($result.ProjectName) failed" -ForegroundColor Red
                } else {
                    Write-Host "  ✗ $($result.ProjectName) FAILED" -ForegroundColor Red
                }
                # Always show output for failed projects (both AI and verbose modes)
                Write-Host "    --- Output (cut down; all of it is in $($result.OutputFile)) ---" -ForegroundColor DarkGray
                $result.Output -split "`n" | ForEach-Object { Write-Host "    $_" -ForegroundColor Gray }
                Write-Host "    --- End output ---" -ForegroundColor DarkGray
            }
        }

        $allPassed = $totalProjectsFailed -eq 0

        $endTime = Get-Date
        $elapsed = $endTime - $startTime
        $elapsedString = if ($elapsed.TotalMinutes -ge 1) {
            "{0:F0}m {1:F0}s" -f [Math]::Floor($elapsed.TotalMinutes), $elapsed.Seconds
        } else {
            "{0:F1}s" -f $elapsed.TotalSeconds
        }

        Write-Host ""
        Write-Host "=== COVERAGE TEST RESULTS ===" -ForegroundColor Cyan
        Write-Host "Duration: $elapsedString" -ForegroundColor Cyan
        $totalTests = $totalTestsPassed + $totalTestsFailed + $totalTestsSkipped
        if ($totalTests -gt 0) {
            Write-Host "Total Tests: $totalTests" -ForegroundColor White
            Write-Host "Passed: $totalTestsPassed" -ForegroundColor Green
            if ($totalTestsFailed -gt 0) { Write-Host "Failed: $totalTestsFailed" -ForegroundColor Red }
            if ($totalTestsSkipped -gt 0) { Write-Host "Skipped: $totalTestsSkipped" -ForegroundColor Yellow }
        }
        Write-Host "Projects Passed: $totalProjectsPassed" -ForegroundColor Green
        Write-Host "Projects Failed: $totalProjectsFailed" -ForegroundColor $(if ($totalProjectsFailed -gt 0) { "Red" } else { "Green" })

        # List failed projects for easy identification
        if ($failedProjects.Count -gt 0) {
            Write-Host ""
            Write-Host "Failed Projects:" -ForegroundColor Red
            foreach ($failedProject in $failedProjects) {
                Write-Host "  - $failedProject" -ForegroundColor Red
            }
        }
        Write-Host ""

        # Generate coverage report (skipped when Run-PR handles it separately)
        if (-not $NoReport) {
            Write-Host ""
            Write-Host "Generating coverage report..." -ForegroundColor Cyan

            # Auto-install reportgenerator: try local manifest first, fall back to global
            $rgInstalled = dotnet tool list -g 2>$null | Select-String "dotnet-reportgenerator-globaltool"
            $rgLocal = dotnet tool list 2>$null | Select-String "dotnet-reportgenerator-globaltool"
            if (-not $rgInstalled -and -not $rgLocal) {
                Write-Host "Installing reportgenerator..." -ForegroundColor Yellow
                dotnet tool restore 2>&1 | Out-Null
                $rgLocal = dotnet tool list 2>$null | Select-String "dotnet-reportgenerator-globaltool"
                if (-not $rgLocal) {
                    dotnet tool install -g dotnet-reportgenerator-globaltool 2>&1 | Out-Null
                }
            }

            # Find cobertura XML files produced by THIS run.
            #
            # TestResults is append-only: every run drops a new GUID-named cobertura file and
            # nothing ever prunes them. Globbing the directory therefore merges every run since
            # the folder was last cleaned -- 1,173 files spanning six months, of which 26 belonged
            # to the current run when this was found. reportgenerator dutifully merges all of it,
            # so the reported percentage described a union of long-superseded code: classes that
            # no longer exist in the tree still appeared in the breakdown at 0%, and the coverable
            # line count ran roughly 2.5x the real figure. A run could be green and the number
            # still meaningless, which makes the whole worklist untrustworthy.
            #
            # Filtering by write time against the run's own start keeps this non-destructive --
            # nothing is deleted, they are simply not counted as if they were current.
            #
            # Under the configuration that ran (#2244): a -Configuration Release run that looked under Debug
            # found nothing, or a stale Debug run's files. @(): one file is not a collection under strict mode.
            $coberturaFiles = @(Get-ChildItem -Path (Join-Path $repoRoot "tests") -Filter "*.cobertura.xml" -Recurse -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match "bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)[/\\]TestResults" -and
                               $_.LastWriteTimeUtc -ge $script:runStartTime })

            # Drop the cobertura of any project that failed or was killed.
            #
            # Stall detection (no change in test count for HangTimeout) and silence detection
            # (HangTimeout * 2) both terminate a project with $process.Kill($true) -- the SIGTERM
            # behind the "Exit code: 143" that shows up in the log. A killed project still flushes
            # a cobertura for whatever executed before the kill, and merging that truncated file is
            # strictly worse than dropping it: the lines its un-run tests would have covered stay
            # in the denominator and are reported as uncovered, indistinguishable from real gaps.
            # The per-class worklist then ranks code that is in fact already tested. Confirmed on
            # run 13, where RecentlyProcessedEventCacheSweepWorker's constructor read 8/8 (the DI
            # registration tests ran) while its ExecuteAsync state machine read 0/20 -- purely
            # because the three tests that drive it never got to run before the kill.
            #
            # Dropping the file is also what the PARTIAL banner already tells the reader happened:
            # "a failed project contributes no cobertura, so its lines leave the denominator."
            if ($truncatedProjects.Count -gt 0) {
                $excludedProjects = $truncatedProjects
                $beforeCount = $coberturaFiles.Count
                $coberturaFiles = @($coberturaFiles | Where-Object {
                    $coberturaPath = $_.FullName
                    $fromFailedProject = $false
                    foreach ($excludedProject in $excludedProjects) {
                        if ($coberturaPath -match "[/\\]tests[/\\]$([regex]::Escape($excludedProject))[/\\]") {
                            $fromFailedProject = $true
                            break
                        }
                    }
                    -not $fromFailedProject
                })
                $droppedCount = $beforeCount - $coberturaFiles.Count
                if ($droppedCount -gt 0) {
                    Write-Host "Excluded $droppedCount truncated cobertura file(s) (project cut short mid-run): $($excludedProjects -join ', ')" -ForegroundColor Yellow
                }
            }

            if ($coberturaFiles.Count -gt 0) {
                $coverageResult = Invoke-CoverageReport -RepoRoot $repoRoot -CoberturaFiles $coberturaFiles -RunWasPartial ($truncatedProjects.Count -gt 0)
                $coveragePct = $coverageResult.CoveragePct
                $totalLines = $coverageResult.TotalLines
                $totalCovered = $coverageResult.TotalCovered
                $htmlReport = $coverageResult.HtmlReport
            } else {
                Write-Host "No cobertura XML files found." -ForegroundColor Yellow
            }
        }

        Write-Host ""
        if ($allPassed) {
            Write-Host "=== STATUS: ALL TESTS PASSED ===" -ForegroundColor Green
            exit 0
        } else {
            Write-Host "=== STATUS: SOME TESTS FAILED ===" -ForegroundColor Red
            exit 1
        }
    }

    # Test type discovery using WhizbangTestType MSBuild property
    # Projects set <WhizbangTestType> (Unit, Component, Integration, ...); $WhizbangTestTypes maps -Mode to the types it runs
    # This replaces regex pattern matching for more explicit control
    $excludePattern = "AppHost|TestUtilities"

    # Cache for project test types (project path -> its WhizbangTestType)
    $script:projectTestTypeCache = @{}

    # Helper function to get WhizbangTestType from a .csproj file
    function Get-ProjectTestType {
        param([string]$CsprojPath)

        # Check cache first
        if ($script:projectTestTypeCache.ContainsKey($CsprojPath)) {
            return $script:projectTestTypeCache[$CsprojPath]
        }

        $testType = $null
        if (Test-Path $CsprojPath) {
            $content = Get-Content $CsprojPath -Raw
            if ($content -match '<WhizbangTestType>(\w+)</WhizbangTestType>') {
                $testType = $matches[1]
            }
        }

        $script:projectTestTypeCache[$CsprojPath] = $testType
        return $testType
    }

    # Whether a project targets -Framework, from its evaluated TargetFramework and TargetFrameworks (#2427), not from
    # its bin/: the samples target net11.0 alone, also in a release build, so a net10.0 leg must not select them,
    # while a project that does target the framework and has no output for it must still fail -NoBuild. True for
    # every project without -Framework, and when the evaluation cannot be read (the guard then names the project).
    # One evaluation per project asked about, cached for the run.
    $script:projectTargetsFrameworkCache = @{}
    function Test-ProjectTargetsFramework {
        param([string]$CsprojPath)
        if (-not $Framework) { return $true }
        if (-not $script:projectTargetsFrameworkCache.ContainsKey($CsprojPath)) {
            $targets = $true
            try {
                $evaluated = ((& dotnet msbuild $CsprojPath -getProperty:TargetFramework -getProperty:TargetFrameworks 2>$null) | Out-String | ConvertFrom-Json).Properties
                $frameworks = @("$($evaluated.TargetFrameworks);$($evaluated.TargetFramework)" -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
                if ($frameworks.Count -gt 0) { $targets = $Framework -in $frameworks }
            } catch {
                $targets = $true
            }
            $script:projectTargetsFrameworkCache[$CsprojPath] = $targets
        }
        return $script:projectTargetsFrameworkCache[$CsprojPath]
    }

    # Cache for project tags (project path -> array of tags)
    $script:projectTagsCache = @{}

    # Helper function to get WhizbangTestTags from a .csproj file
    function Get-ProjectTags {
        param([string]$CsprojPath)

        # Check cache first
        if ($script:projectTagsCache.ContainsKey($CsprojPath)) {
            return $script:projectTagsCache[$CsprojPath]
        }

        $tags = @()
        if (Test-Path $CsprojPath) {
            $content = Get-Content $CsprojPath -Raw
            if ($content -match '<WhizbangTestTags>([^<]+)</WhizbangTestTags>') {
                $tags = $matches[1] -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' }
            }
        }

        $script:projectTagsCache[$CsprojPath] = $tags
        return $tags
    }

    # Helper function to test if a DLL has a specific tag
    function Test-HasTag {
        param(
            [System.IO.FileInfo]$DllFile,
            [string]$TagToMatch
        )

        $csprojPath = Get-CsprojForDll $DllFile
        if (-not $csprojPath) { return $false }

        $tags = Get-ProjectTags $csprojPath
        return $tags -contains $TagToMatch
    }

    # Helper function to find the .csproj for a DLL
    function Get-CsprojForDll {
        param([System.IO.FileInfo]$DllFile)

        $dllName = [System.IO.Path]::GetFileNameWithoutExtension($DllFile.Name)
        $projectDir = $DllFile.DirectoryName -replace "[/\\]bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)$", ""
        $csprojPath = Join-Path $projectDir "$dllName.csproj"

        if (Test-Path $csprojPath) {
            return $csprojPath
        }
        return $null
    }

    # Helper function to test if a DLL belongs to a test type this run selects ($selectedTestTypes,
    # derived from -Mode through $WhizbangTestTypes)
    function Test-IsSelectedTestType {
        param([System.IO.FileInfo]$DllFile)

        $csprojPath = Get-CsprojForDll $DllFile
        if (-not $csprojPath) { return $false }

        $testType = Get-ProjectTestType $csprojPath
        return $testType -in $selectedTestTypes
    }

    # Helper function to test if a DLL has a valid test type defined
    function Test-HasTestType {
        param([System.IO.FileInfo]$DllFile)

        $csprojPath = Get-CsprojForDll $DllFile
        if (-not $csprojPath) { return $false }

        $testType = Get-ProjectTestType $csprojPath
        return $null -ne $testType
    }

    # Written, not Write-Error: this script stops on errors, and its trap re-throws a Write-Error as a
    # bare "ScriptHalted" with the message lost. A workflow error annotation under GitHub Actions.
    function Write-RunError([string]$Message) {
        if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::error::$Message" } else { Write-Host $Message -ForegroundColor Red }
    }

    # The one error for a run that found nothing to run (#2244), whichever selection found it, naming the
    # selection and the build output it looked in.
    function Exit-NoTestAssemblies([string]$Selection, [string]$Hint) {
        Write-RunError ("No test assemblies found: $Selection matched no test DLL in bin/$Configuration/$($script:TestFrameworks -join '|'), " +
            "so nothing ran. $Hint")
        exit 1
    }

    # The projects in Whizbang.slnx: full path -> the path the solution names it by.
    function Get-SolutionProjectMap {
        $solutionPath = Join-Path -Path $repoRoot -ChildPath 'Whizbang.slnx'
        $map = @{}
        if (Test-Path $solutionPath) {
            foreach ($m in [regex]::Matches((Get-Content $solutionPath -Raw), '<Project Path="([^"]+\.csproj)"')) {
                $map[[System.IO.Path]::GetFullPath((Join-Path -Path $repoRoot -ChildPath $m.Groups[1].Value))] = $m.Groups[1].Value
            }
        }
        return $map
    }

    # Whether this run has built the whole solution (Ensure-BuildExists), which builds every project in it.
    $script:solutionBuilt = $false

    # Helper function to ensure build exists for dynamic DLL discovery
    function Ensure-BuildExists {
        # Discovery maps a BUILT DLL back to its .csproj and only then reads <WhizbangTestType>, so a
        # project with no build output is invisible — its type is never read and it can never be
        # selected. "Does ANY test DLL exist?" is therefore the wrong question: a previous run of a
        # different mode leaves that mode's DLLs on disk, which satisfies an any-DLL check while every
        # project belonging to the REQUESTED mode remains unbuilt. Observed: after a -Mode AiUnit run,
        # -Mode AiIntegrations found zero of the nine projects declaring
        # <WhizbangTestType>Integration</WhizbangTestType> and reported it as a missing-property
        # problem — sending the operator to inspect metadata that was already correct, while the real
        # cause was simply that those projects had never been built in that working tree.
        #
        # Compare DECLARED test projects against build output instead, so any unbuilt test project
        # triggers the build regardless of which mode asked.
        #
        # Only projects the solution builds count. The build below is `dotnet build` of the solution,
        # so a project outside it (a benchmark, the soak suite) stays unbuilt however often it runs:
        # counting one made every invocation rebuild the whole solution for nothing. In CI that was
        # every test suite, about eight minutes each, on every run.
        $solutionProjects = Get-SolutionProjectMap
        $declaredProjects = @(
            Get-ChildItem -Path $repoRoot -Recurse -Filter "*.csproj" -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName.Substring($repoRoot.Length) -notmatch "[/\\]\.worktrees[/\\]" } |
                Where-Object { $_.FullName -notmatch "[/\\](bin|obj)[/\\]" } |
                Where-Object { $solutionProjects.Count -eq 0 -or $solutionProjects.ContainsKey($_.FullName) } |
                Where-Object { (Get-Content $_.FullName -Raw -ErrorAction SilentlyContinue) -match '<WhizbangTestType>' }
        )

        $unbuilt = @(
            $declaredProjects | Where-Object {
                $projectName = [System.IO.Path]::GetFileNameWithoutExtension($_.Name)
                $projectDirectory = $_.DirectoryName
                # Unbuilt means no framework's output at all: a sample builds net11.0 only, also in a release build.
                @($script:TestFrameworks | Where-Object {
                    Test-Path ([System.IO.Path]::Combine($projectDirectory, "bin", $Configuration, $_, "$projectName.dll"))
                }).Count -eq 0
            }
        )

        if ($unbuilt.Count -gt 0) {
            # -NoBuild is a promise that the build output is already here (CI downloads it). Never
            # compile behind it. CI suites download only their own slice of the build
            # (.github/scripts/Get-TestSlice.ps1), so most projects are legitimately absent; what must
            # never be absent is a project THIS run selects, because discovery would skip it without a
            # word and its tests would silently stop running. That is an error, naming the projects.
            if ($NoBuild) {
                $selected = @($unbuilt | Where-Object {
                    (Get-ProjectTestType $_.FullName) -in $selectedTestTypes -and
                    (-not $Tag -or (@(Get-ProjectTags $_.FullName) -contains $Tag)) -and
                    (Test-TestProjectSelected -Path $_.FullName -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter) -and
                    (Test-ProjectTargetsFramework $_.FullName)
                })
                if ($selected.Count -gt 0) {
                    $names = ($selected | ForEach-Object { [System.IO.Path]::GetFileNameWithoutExtension($_.Name) }) -join ', '
                    # Written, not Write-Error: this script stops on errors, and its trap re-throws a
                    # Write-Error as a bare "ScriptHalted" with the message lost.
                    $message = "-NoBuild: this run selects $($selected.Count) test project(s) with no $Configuration build output, so their tests would not run: $names. In CI, the suite's build slice is missing them (.github/scripts/Get-TestSlice.ps1)."
                    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::error::$message" } else { Write-Host $message -ForegroundColor Red }
                    exit 1
                }
                return
            }
            # A project that does not target -Framework never has its output, so it is not unbuilt.
            $unbuilt = @($unbuilt | Where-Object { Test-ProjectTargetsFramework $_.FullName })
            if ($unbuilt.Count -eq 0) { return }
            if (-not $useAiOutput) {
                Write-Host "$($unbuilt.Count) declared test project(s) have no $Configuration build output; building solution first..." -ForegroundColor Yellow
            } else {
                Write-Host "Building solution ($($unbuilt.Count) test project(s) not built)..." -ForegroundColor Gray
            }
            # The configuration discovery then reads (#2244): without it the build wrote Debug, and a
            # -Configuration Release run found no test assembly and exited 1 having run nothing.
            & dotnet build --configuration $Configuration --verbosity quiet @fastBuildArgs
            if ($LASTEXITCODE -ne 0) {
                Write-RunError "Build failed. Cannot discover test projects."
                exit 1
            }
            $script:solutionBuilt = $true
        }
    }

    # Builds every project behind the test modules this run is about to run (#2685). `dotnet test --test-modules`
    # builds nothing, and Ensure-BuildExists builds only when some test project has no output at all, so without
    # this a run tests whatever was last built rather than the tree: a test added since then never runs, and a
    # failure can belong to code that has since changed. -NoBuild skips it, because there the build output is the
    # tree's (CI downloads it). Projects in the solution build together through a solution filter, in parallel
    # and with their dependencies once; a project outside it builds on its own. A solution build this run already
    # did covers every project in the solution.
    function Build-RunProjects {
        param([string[]]$ModulePaths)
        if ($NoBuild) { return }
        $solution = Get-SolutionProjectMap
        $inSolution = [System.Collections.Generic.List[string]]::new()
        $outside = [System.Collections.Generic.List[string]]::new()
        foreach ($module in @($ModulePaths | Sort-Object -Unique)) {
            $csproj = Get-CsprojForDll ([System.IO.FileInfo]::new($module))
            if (-not $csproj) { continue }
            $full = [System.IO.Path]::GetFullPath($csproj)
            if ($solution.ContainsKey($full)) {
                if (-not $script:solutionBuilt -and -not $inSolution.Contains($solution[$full])) { $inSolution.Add($solution[$full]) }
            } elseif (-not $outside.Contains($full)) {
                $outside.Add($full)
            }
        }
        $count = $inSolution.Count + $outside.Count
        if ($count -eq 0) { return }
        Write-Host "Building the $count test project(s) this run runs..." -ForegroundColor Gray
        $failed = @()
        if ($inSolution.Count -gt 0) {
            $filter = Join-Path ([System.IO.Path]::GetTempPath()) "run-tests-$PID-$([guid]::NewGuid().ToString('N')).slnf"
            @{ solution = @{ path = (Join-Path $repoRoot 'Whizbang.slnx'); projects = @($inSolution) } } |
                ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $filter
            try {
                & dotnet build $filter --configuration $Configuration --verbosity quiet @fastBuildArgs
                if ($LASTEXITCODE -ne 0) { $failed += @($inSolution | ForEach-Object { [System.IO.Path]::GetFileNameWithoutExtension($_) }) }
            } finally {
                Remove-Item -LiteralPath $filter -ErrorAction SilentlyContinue
            }
        }
        foreach ($project in $outside) {
            & dotnet build $project --configuration $Configuration --verbosity quiet @fastBuildArgs
            if ($LASTEXITCODE -ne 0) { $failed += [System.IO.Path]::GetFileNameWithoutExtension($project) }
        }
        if ($failed.Count -gt 0) {
            Write-RunError "Build failed for the test project(s) this run runs ($($failed -join ', ')), so none of them ran."
            exit 1
        }
    }

    # Helper function to check if a DLL is in its primary project location (not copied to another project's bin folder)
    # When project A references project B, B's DLL gets copied to A's bin folder. This causes duplicate test discovery.
    # We only want to run each test DLL from its primary location (where DLL name matches project folder name).
    function Test-IsPrimaryTestDll {
        param([System.IO.FileInfo]$DllFile)
        $dllName = [System.IO.Path]::GetFileNameWithoutExtension($DllFile.Name)
        $projectDir = $DllFile.DirectoryName -replace "[/\\]bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)$", ""
        $projectName = [System.IO.Path]::GetFileName($projectDir)
        return $dllName -eq $projectName
    }

    # Use --test-modules with explicit DLL discovery for project filtering
    # This allows us to properly exclude AppHost projects which aren't test projects
    # Tag filtering applies to all discovery modes
    if ($Tag) {
        Ensure-BuildExists
        # Find all test DLLs and filter by tag
        $tagFilteredDlls = @(Get-ChildItem -Path $repoRoot -Recurse -Filter "*Tests.dll" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName.Substring($repoRoot.Length) -notmatch "[/\\]\.worktrees[/\\]" } |
            Where-Object { $_.FullName -match "bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)[/\\]" } |
            Where-Object { $_.Name -notmatch $excludePattern } |
            Where-Object { Test-TestProjectSelected -Path $_.FullName -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter } |
            Where-Object { Test-IsPrimaryTestDll $_ } |
            Where-Object { Test-HasTag $_ $Tag })

        # Apply test type filtering based on mode
        $tagFilteredDlls = @($tagFilteredDlls | Where-Object { Test-IsSelectedTestType $_ })

        if ($tagFilteredDlls.Count -gt 0) {
            $dllPaths = $tagFilteredDlls | ForEach-Object { [System.IO.Path]::GetRelativePath($repoRoot, $_.FullName) }
            $testArgs += "--test-modules"
            $testArgs += ($dllPaths -join ";")
            $script:testModulePaths = @($dllPaths | ForEach-Object { Join-Path $repoRoot $_ })

            if (-not $useAiOutput) {
                Write-Host "Discovered $($tagFilteredDlls.Count) test projects with tag '$Tag'" -ForegroundColor Gray
            }
        } else {
            Exit-NoTestAssemblies "tag '$Tag'" "Check for build failures first, then that the projects have <WhizbangTestTags>$Tag</WhizbangTestTags>."
        }
    } elseif ($ProjectFilter) {
        Ensure-BuildExists
        # Find DLLs matching the filter, excluding AppHost and ensuring they're primary test DLLs
        # IMPORTANT: Only match *Tests.dll to avoid picking up non-test DLLs like Whizbang.Data.EFCore.Postgres.dll.
        # "*Tests.dll", not "*.Tests.dll": a project named ...IntegrationTests (no dot) was invisible to
        # every pattern here and never ran (#1196). Every match is still checked against its project's
        # declared test type, so the wider pattern admits no assembly that is not a test project.
        # The filters select by project name, as a regular expression (#2974): this used to glob the file name with
        # the pattern, so a regular expression ("^A\.Tests$") matched no file.
        $filteredDlls = @(Get-ChildItem -Path $repoRoot -Recurse -Filter "*Tests.dll" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName.Substring($repoRoot.Length) -notmatch "[/\\]\.worktrees[/\\]" } |
            Where-Object { $_.FullName -match "bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)[/\\]" } |
            Where-Object { $_.Name -notmatch "AppHost" } |
            Where-Object { Test-TestProjectSelected -Path $_.FullName -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter } |
            Where-Object { Test-IsPrimaryTestDll $_ } |
            ForEach-Object { [System.IO.Path]::GetRelativePath($repoRoot, $_.FullName) })

        if ($filteredDlls.Count -gt 0) {
            $testArgs += "--test-modules"
            $testArgs += ($filteredDlls -join ";")
            $script:testModulePaths = @($filteredDlls | ForEach-Object { Join-Path $repoRoot $_ })

            if (-not $useAiOutput) {
                Write-Host "Discovered $($filteredDlls.Count) test projects matching '$ProjectFilter'" -ForegroundColor Gray
            }
        } else {
            Exit-NoTestAssemblies "project filter '$ProjectFilter'" "Check for build failures first, then the project name."
        }
    } else {
        # Run every project whose WhizbangTestType this mode selects ($selectedTestTypes)
        Ensure-BuildExists
        $selectedDlls = @(Get-ChildItem -Path $repoRoot -Recurse -Filter "*Tests.dll" -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName.Substring($repoRoot.Length) -notmatch "[/\\]\.worktrees[/\\]" } |
            Where-Object { $_.FullName -match "bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)[/\\]" } |
            Where-Object { Test-TestProjectSelected -Path $_.FullName -ExcludeProjectFilter $ExcludeProjectFilter } |
            Where-Object { Test-IsPrimaryTestDll $_ } |
            Where-Object { Test-IsSelectedTestType $_ } |
            ForEach-Object { [System.IO.Path]::GetRelativePath($repoRoot, $_.FullName) })

        $typeList = $selectedTestTypes -join ', '
        if ($selectedDlls.Count -gt 0) {
            $testArgs += "--test-modules"
            $testArgs += ($selectedDlls -join ";")
            $script:testModulePaths = @($selectedDlls | ForEach-Object { Join-Path $repoRoot $_ })

            if (-not $useAiOutput) {
                Write-Host "Discovered $($selectedDlls.Count) test projects (WhizbangTestType: $typeList)" -ForegroundColor Gray
            }
        } else {
            Exit-NoTestAssemblies "WhizbangTestType $typeList" ("Discovery reads <WhizbangTestType> from the .csproj " +
                "behind each BUILT DLL, so a project with no output there is invisible even when the property is " +
                "correct. Check for build failures first, then the property.")
        }
    }

    Build-RunProjects -ModulePaths $script:testModulePaths

    # The images the integration projects' fixtures start, pulled here where no test's timeout runs (#3309).
    Install-RunFixtureImage -ProjectPath @($script:testModulePaths | ForEach-Object { Get-CsprojForDll ([System.IO.FileInfo]::new($_)) } | Where-Object { $_ })

    # Each module's results (TRX, Cobertura, binary coverage, a hang dump) beside its own DLL, in
    # bin/<config>/<framework>/TestResults, where the CI uploads, Test-CoverageCollected.ps1 and the coverage report
    # below look. Since Testing Platform 2.5 `dotnet test` writes every module's results to TestResults under its
    # working directory (the repository root here), and no option puts them back beside the module: a module's
    # testconfig resultDirectory resolves against the working directory as well. So the run writes one directory per
    # module under a scratch directory and Move-ModuleTestResult moves each one back after the run, and again in the
    # finally block below so a run that ends any other way still leaves its results where they are uploaded from.
    $script:moduleResultsRoot = Join-Path $repoRoot "TestResults" "by-module"
    $testArgs += Get-ModuleResultsArgument -ResultsRoot $script:moduleResultsRoot

    # Every module also reports its own stalls (#2733, tests/StalledTestReport.cs): after half the hang dump timeout with
    # no test starting or finishing it writes the tests still running to TestResults/<module>_<pid>_stalled.log, where
    # the suites upload the hang dumps from. The platform's hang dump prints that list only after naming the dump file,
    # and naming it can throw, which aborts the module with no list at all. Without a hang dump the report is off, even
    # when the calling shell had it on; the finally block below puts the shell's values back.
    $script:stalledTestReportDirectory = Join-Path $repoRoot "TestResults"
    $script:stalledTestReportEnvironment = Enable-StalledTestReport -HangDumpTimeout $HangDumpTimeout -ResultsDirectory $script:stalledTestReportDirectory

    # Use --treenode-filter for test name filtering (MTP native filtering)
    # Pattern: /*/*/*/*{Filter}* matches any assembly/namespace/class/method containing the filter
    if ($TestFilter) {
        $testArgs += "--treenode-filter"
        $testArgs += "/*/*/*/*$TestFilter*"
    }

    # FailFast tracking (declared at outer scope for finally block access)
    $failFastTriggered = $false

    # Everything the run prints, kept when it fails (#3235): the summary below shows only what it can parse.
    $script:runOutput = Start-RunOutput -Directory (Join-Path $repoRoot "TestResults")
    $stderrContent = ""

    # Run tests
    if (-not $useAiOutput) {
        $cmdDisplay = "dotnet " + ($testArgs -join " ")
        if ($cmdDisplay.Length -gt 100) {
            $cmdDisplay = $cmdDisplay.Substring(0, 97) + "..."
        }
        Write-Host "Executing: $cmdDisplay" -ForegroundColor Gray
        Write-Host ""
    } else {
        Write-Host "Starting test execution..." -ForegroundColor Gray
        Write-Host ""
        # Flush output immediately so background processes show status right away
        [Console]::Out.Flush()
    }

    # Process output based on mode
    if ($useAiOutput) {
        # AI mode: Stream and filter with smart progress updates
        $totalTests = 0
        $totalPassed = 0
        $totalFailed = 0
        $totalSkipped = 0
        $failedTests = @()
        $testDetails = @{}  # Dictionary to store detailed error info per test
        $buildErrors = @()
        $buildWarnings = @()
        $projectErrors = @()  # Track test project-level errors (not individual test failures)
        $infrastructureErrors = 0  # Track MTP infrastructure error count from summary
        $crashLines = @()  # Lines reporting a test process that died mid-suite (#2231)
        $currentFailedTest = $null
        $capturingStackTrace = $false
        $stackTraceLines = @()

        # Progress tracking
        # Two separate tracking systems:
        # 1. In-progress counts (highest seen from progress lines) - approximate, for display during execution
        # 2. Completed counts (from summary lines) - accurate, for final reporting
        $startTime = Get-Date
        $lastProgressTime = $startTime
        $lastOutputTime = $startTime
        $lastHangCheckTime = $startTime
        $lastTotalTests = 0
        $lastTotalFailed = 0
        $lineCounter = 0
        $hangWarningShown = $false

        # Stall detection: kill when test counts don't change for 3 minutes
        $lastCountChangeTime = $startTime
        $lastCountChangeTotal = 0

        # Track completed project results separately (from summary lines)
        $completedPassed = 0
        $completedFailed = 0
        $completedSkipped = 0

        # Track in-progress estimates per project (keyed by assembly DLL name)
        $perProjectProgress = @{}
        $inProgressPassed = 0
        $inProgressFailed = 0
        $inProgressSkipped = 0

        # Track the most recently completed test name for progress display
        $lastTestName = ""

        # FailFast tracking (set at outer scope, used here)
        $firstFailureDetails = $null

        # Start process with redirected output so we can kill it on failure
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = "dotnet"
        $psi.Arguments = $testArgs -join " "
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.WorkingDirectory = $repoRoot

        $process = [System.Diagnostics.Process]::new()
        $process.StartInfo = $psi

        # Collect stderr asynchronously
        $stderrBuilder = [System.Text.StringBuilder]::new()
        $stderrEvent = Register-ObjectEvent -InputObject $process -EventName ErrorDataReceived -Action {
            if ($EventArgs.Data) {
                $stderrBuilder.AppendLine($EventArgs.Data) | Out-Null
            }
        }

        $process.Start() | Out-Null
        $process.BeginErrorReadLine()

        # Read stdout line by line with hang detection
        # Use async read with periodic timeout checks
        $reader = $process.StandardOutput
        $readTask = $null

        while (-not $process.HasExited -or -not $reader.EndOfStream) {
            # Start async read if not already pending
            if ($null -eq $readTask -or $readTask.IsCompleted) {
                if ($reader.EndOfStream) { break }
                $readTask = $reader.ReadLineAsync()
            }

            # Wait for read with timeout (500ms) to allow hang detection
            $completed = $readTask.Wait(500)

            if ($completed) {
                $lineStr = $readTask.Result
                $readTask = $null  # Reset for next read

                if ($null -eq $lineStr) { continue }
                $script:runOutput.Writer.WriteLine($lineStr)

                $lineCounter++
                $lastOutputTime = Get-Date
                $hangWarningShown = $false  # Reset warning on new output
            } else {
                # No output received - check for hang condition AND time-based progress
                $now = Get-Date
                $silentSeconds = ($now - $lastOutputTime).TotalSeconds
                $elapsedSinceLastProgress = ($now - $lastProgressTime).TotalSeconds

                # Update parent progress bars every 2 seconds (realtime ticking)
                if (-not $script:lastParentProgressUpdate -or ($now - $script:lastParentProgressUpdate).TotalSeconds -ge 2) {
                    Update-ParentProgress
                    $script:lastParentProgressUpdate = $now
                }

                # Time-based progress update (even when no output)
                if ($elapsedSinceLastProgress -ge $ProgressInterval) {
                    $elapsedMinutes = [Math]::Floor(($now - $startTime).TotalMinutes)
                    $displayPassed = if ($completedPassed -gt 0) { $completedPassed } else { $inProgressPassed }
                    $displayFailed = if ($completedFailed -gt 0) { $completedFailed } else { $inProgressFailed }
                    $displaySkipped = if ($completedSkipped -gt 0) { $completedSkipped } else { $inProgressSkipped }
                    $displayTotal = $displayPassed + $displayFailed + $displaySkipped

                    if ($displayTotal -gt 0) {
                        $failureIndicator = if ($displayFailed -gt 0) { " ⚠️" } else { "" }
                        $currentTestInfo = if ($lastTestName) { " - Current test: $lastTestName" } else { "" }
                        Write-Host "[$($elapsedMinutes)m] Progress: ~$displayPassed passed, ~$displayFailed failed, ~$displaySkipped skipped$failureIndicator (in progress)$currentTestInfo" -ForegroundColor Gray
                    } else {
                        Write-Host "[$($elapsedMinutes)m] Running... (building or preparing tests)" -ForegroundColor DarkGray
                    }
                    Update-ParentProgress
                    $lastProgressTime = $now
                }

                # Hang detection (silent output OR stalled progress)
                if ($HangTimeout -gt 0 -and ($now - $lastHangCheckTime).TotalSeconds -ge 10) {
                    $lastHangCheckTime = $now

                    # Stall detection: test counts haven't changed for HangTimeout seconds
                    $stalledSeconds = ($now - $lastCountChangeTime).TotalSeconds
                    if ($lastCountChangeTotal -gt 0 -and $stalledSeconds -ge $HangTimeout) {
                        Write-Host ""
                        Write-Host "=== STALL DETECTED ===" -ForegroundColor Red
                        Write-Host "Test count stuck at $lastCountChangeTotal for $([Math]::Floor($stalledSeconds)) seconds. Terminating." -ForegroundColor Red
                        if ($lastTestName) {
                            Write-Host "Last test seen: $lastTestName" -ForegroundColor Yellow
                        }
                        Write-Host ""
                        try {
                            $process.Kill($true)
                        } catch { }
                        $failFastTriggered = $true
                        $failedTests += "STALL: Test execution stalled for $([Math]::Floor($stalledSeconds))s at $lastCountChangeTotal tests"
                        $testDetails["STALL: Test execution stalled"] = @{
                            "ErrorMessage" = "Test count did not increase for $([Math]::Floor($stalledSeconds)) seconds. A test or fixture is likely hanging."
                            "StackTrace" = "Last test: $lastTestName"
                            "Exception" = "StallDetected"
                        }
                        break
                    }

                    if ($silentSeconds -ge ($HangTimeout * 2)) {
                        # Hard hang - terminate
                        Write-Host ""
                        Write-Host "=== HANG DETECTED ===" -ForegroundColor Red
                        Write-Host "No output for $([Math]::Floor($silentSeconds)) seconds. Terminating test run." -ForegroundColor Red

                        # Show any stderr that was captured (may contain error info)
                        $stderrContent = $stderrBuilder.ToString().Trim()
                        if ($stderrContent) {
                            Write-Host ""
                            Write-Host "Error output:" -ForegroundColor Yellow
                            $stderrContent -split "`n" | Select-Object -First 20 | ForEach-Object {
                                Write-Host "  $_" -ForegroundColor Gray
                            }
                        }

                        Write-Host ""
                        try {
                            $process.Kill($true)
                        } catch { }
                        $failFastTriggered = $true
                        break
                    } elseif ($silentSeconds -ge $HangTimeout -and -not $hangWarningShown) {
                        # Soft hang - warning
                        $elapsedMinutes = [Math]::Floor(($now - $startTime).TotalMinutes)
                        Write-Host "[$($elapsedMinutes)m] ⚠️ No output for $([Math]::Floor($silentSeconds))s - possible hang (will terminate at $($HangTimeout * 2)s)" -ForegroundColor Yellow
                        $hangWarningShown = $true
                    }
                }
                continue  # Continue loop without processing (no line received)
            }

            # Strip ANSI escape sequences for reliable regex matching
            # TUnit outputs color codes (e.g., \e[31m) that break summary line parsing
            $cleanLine = $lineStr -replace '\e\[[0-9;]*m', ''
            # Checked before the parse below, which claims a line for one purpose only.
            $crashLines += @(Select-TestProcessCrashLine -Line $cleanLine)

            # Capture test counts from TUnit progress format: [+passed/xfailed/?skipped]
            # Format: [+N/xN/?N] Assembly.dll (tfm|arch) - TestName (duration)
            # Track per-project counts and sum for accurate parallel progress
            if ($cleanLine -match '\[\+(\d+)/x(\d+)/\?(\d+)\]\s+(\S+\.dll)') {
                $projectKey = $matches[4]
                $perProjectProgress[$projectKey] = @{
                    Passed = [int]$matches[1]
                    Failed = [int]$matches[2]
                    Skipped = [int]$matches[3]
                }

                # Sum across all projects for in-progress totals
                $inProgressPassed = 0; $inProgressFailed = 0; $inProgressSkipped = 0
                foreach ($proj in $perProjectProgress.Values) {
                    $inProgressPassed += $proj.Passed
                    $inProgressFailed += $proj.Failed
                    $inProgressSkipped += $proj.Skipped
                }

                # Extract currently running test name
                if ($lineStr -match ' - ([^\(]+)\s*\(') {
                    $lastTestName = $matches[1].Trim()
                }
            }
            # Capture final summary lines - these are the accurate completed counts
            # Clear per-project tracking when a project completes to avoid double-counting
            # Use $cleanLine (ANSI-stripped) because TUnit wraps these in color codes
            elseif ($cleanLine -match "^\s*succeeded:\s+(\d+)\s*$") {
                $completedPassed += [int]$matches[1]
                # Clear all per-project tracking — we can't tell which project finished,
                # but completed counts are authoritative and will catch up
                $perProjectProgress.Clear()
                $inProgressPassed = 0
            }
            elseif ($cleanLine -match "^\s*failed:\s+(\d+)\s*$") {
                $completedFailed += [int]$matches[1]
                $inProgressFailed = 0
            }
            elseif ($cleanLine -match "^\s*skipped:\s+(\d+)\s*$") {
                $completedSkipped += [int]$matches[1]
                $inProgressSkipped = 0
            }

            # Calculate display totals
            # completedPassed/Failed/Skipped are summed from authoritative "succeeded:/failed:/skipped:" summary lines
            # inProgressPassed/Failed/Skipped are summed across all running projects' latest progress lines
            $inProgressTotal = $inProgressPassed + $inProgressFailed + $inProgressSkipped
            $totalPassed = $completedPassed + $inProgressPassed
            $totalFailed = $completedFailed + $inProgressFailed
            $totalSkipped = $completedSkipped + $inProgressSkipped
            $totalTests = $totalPassed + $totalFailed + $totalSkipped

            # Smart progress updates
            # Check time on every line (cheap operation) to ensure consistent interval reporting
            $now = Get-Date
            $elapsedSinceLastProgress = ($now - $lastProgressTime).TotalSeconds
            $countsChanged = $LiveUpdates -and ($totalTests -ne $lastTotalTests -or $totalFailed -ne $lastTotalFailed)

            # Show progress if:
            # - ProgressInterval elapsed (always), OR
            # - LiveUpdates mode and counts changed
            $shouldShow = $elapsedSinceLastProgress -ge $ProgressInterval -or $countsChanged

            if ($shouldShow) {
                $elapsedMinutes = [Math]::Floor(($now - $startTime).TotalMinutes)

                if ($totalTests -gt 0 -or $inProgressTotal -gt 0) {
                    # Show test progress
                    $failureIndicator = if ($totalFailed -gt 0) { " ⚠️" } else { "" }
                    $currentTestInfo = if ($lastTestName) { " - Current test: $lastTestName" } else { "" }
                    # Show running indicator when tests are actively executing
                    if ($inProgressTotal -gt 0) {
                        Write-Host "[$($elapsedMinutes)m] Progress: ~$totalPassed passed, ~$totalFailed failed, ~$totalSkipped skipped$failureIndicator (in progress)$currentTestInfo" -ForegroundColor Gray
                    } else {
                        # All projects finished — completed counts are authoritative
                        Write-Host "[$($elapsedMinutes)m] Complete: $completedPassed passed, $completedFailed failed, $completedSkipped skipped$failureIndicator" -ForegroundColor Gray
                    }
                } else {
                    # Show heartbeat (building/not yet testing)
                    Write-Host "[$($elapsedMinutes)m] Running... (building or preparing tests)" -ForegroundColor DarkGray
                }
                Update-ParentProgress

                $lastProgressTime = $now
                $lastTotalTests = $totalTests
                $lastTotalFailed = $totalFailed

                # Track when counts actually change (for stall detection)
                if ($totalTests -ne $lastCountChangeTotal) {
                    $lastCountChangeTime = $now
                    $lastCountChangeTotal = $totalTests
                }
            }

            # Track last completed test name from passed/skipped lines for progress display
            if ($cleanLine -match "^passed\s+([^\(]+)\s+\(" -or $cleanLine -match "^skipped\s+([^\(]+)\s+\(") {
                $lastTestName = $matches[1].Trim()
            }

            # Capture failed test names (lines starting with "failed " followed by test name)
            # Note: This is an independent if block, not chained to progress display
            # Use $cleanLine because TUnit wraps "failed" in ANSI red color codes
            if ($cleanLine -match "^failed\s+([^\(]+)\s+\(") {
                # Save previous test's stack trace if we were capturing
                if ($currentFailedTest -and $stackTraceLines.Count -gt 0) {
                    $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
                    $stackTraceLines = @()
                }

                $testName = $matches[1].Trim()
                $lastTestName = $testName
                # Exclude false positives (EF Core logging, etc.)
                if ($testName -notmatch "executing|DbCommand|Executed") {
                    $failedTests += $testName
                    $currentFailedTest = $testName
                    $testDetails[$testName] = @{
                        "ErrorMessage" = ""
                        "StackTrace" = ""
                        "Exception" = ""
                    }
                    $capturingStackTrace = $false

                    # FailFast: If this is the first failure and FailFast is enabled,
                    # continue reading to capture error details, then stop
                    if ($FailFast -and -not $failFastTriggered) {
                        $failFastTriggered = $true
                        $firstFailureDetails = $testName

                        # Read up to 50 more lines to capture exception and stack trace
                        $extraLines = 0
                        $maxExtraLines = 50
                        while (-not $reader.EndOfStream -and $extraLines -lt $maxExtraLines) {
                            $extraLine = $reader.ReadLine()
                            if ($null -eq $extraLine) { continue }
                            $extraLines++

                            $cleanExtra = $extraLine -replace '\e\[[0-9;]*m', ''

                            # Capture exception type
                            if ($cleanExtra -match "^\s*(System\.\w+Exception|TUnit\.\w+Exception|.*Exception):\s*(.+)") {
                                $testDetails[$currentFailedTest]["Exception"] = $matches[1].Trim()
                                $testDetails[$currentFailedTest]["ErrorMessage"] = $matches[2].Trim()
                            }
                            # Capture stack trace
                            elseif ($cleanExtra -match "^\s+at\s+[\w\.]+") {
                                $stackTraceLines += $cleanExtra.Trim()
                            }
                            elseif ($cleanExtra -match "^\s+in\s+.*:\s*line\s+\d+") {
                                $stackTraceLines += $cleanExtra.Trim()
                            }
                            # Stop when we hit the next test or summary
                            elseif ($cleanExtra -match "^(failed|passed|skipped|Test run summary|succeeded:)") {
                                break
                            }
                        }

                        # Save captured stack trace
                        if ($stackTraceLines.Count -gt 0) {
                            $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
                        }

                        # Kill the process immediately
                        Write-Host ""
                        Write-Host "=== FAIL-FAST TRIGGERED ===" -ForegroundColor Red
                        Write-Host "Stopping test run due to first failure." -ForegroundColor Red
                        Write-Host ""

                        try {
                            $process.Kill($true)  # Kill process tree
                        } catch {
                            # Process may have already exited
                        }
                        break  # Exit the while loop
                    }
                }
            }
            # Capture error messages and exception details for current failed test
            elseif ($currentFailedTest) {
                # Detect exception type lines (e.g., "System.InvalidOperationException: Message")
                if ($cleanLine -match "^\s*(System\.\w+Exception|TUnit\.\w+Exception|.*Exception):\s*(.+)") {
                    $testDetails[$currentFailedTest]["Exception"] = $matches[1].Trim()
                    $testDetails[$currentFailedTest]["ErrorMessage"] = $matches[2].Trim()
                }
                # Detect assertion failure messages (TUnit specific patterns)
                elseif ($cleanLine -match "Expected:?\s*(.+)") {
                    $testDetails[$currentFailedTest]["ErrorMessage"] += "`nExpected: " + $matches[1].Trim()
                }
                elseif ($cleanLine -match "Actual:?\s*(.+)") {
                    $testDetails[$currentFailedTest]["ErrorMessage"] += "`nActual: " + $matches[1].Trim()
                }
                elseif ($cleanLine -match "But was:?\s*(.+)") {
                    $testDetails[$currentFailedTest]["ErrorMessage"] += "`nBut was: " + $matches[1].Trim()
                }
                # Detect start of stack trace (lines with "at " followed by namespace/method)
                elseif ($cleanLine -match "^\s+at\s+[\w\.]+") {
                    $capturingStackTrace = $true
                    $stackTraceLines += $cleanLine.Trim()
                }
                # Continue capturing stack trace lines
                elseif ($capturingStackTrace) {
                    # Stack trace continues if line starts with whitespace and contains "at " or file path
                    if ($cleanLine -match "^\s+at\s+" -or $cleanLine -match "^\s+in\s+.*:\s*line\s+\d+") {
                        $stackTraceLines += $cleanLine.Trim()
                    }
                    else {
                        # Stack trace ended
                        $capturingStackTrace = $false
                        if ($stackTraceLines.Count -gt 0) {
                            $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
                            $stackTraceLines = @()
                        }
                    }
                }
                # Generic error message capture (non-empty lines that don't match other patterns)
                elseif ($cleanLine.Trim() -ne "" -and
                        $cleanLine -notmatch "^\s*(duration|total|failed|succeeded|skipped|passed):" -and
                        $cleanLine -notmatch "^(Building|Determining|Restored)" -and
                        $testDetails[$currentFailedTest]["ErrorMessage"] -eq "") {
                    $testDetails[$currentFailedTest]["ErrorMessage"] = $cleanLine.Trim()
                }
            }
            # Capture test project errors (e.g., "Whizbang.Data.Postgres.Tests.dll failed with 1 error(s)")
            # Use $cleanLine because TUnit wraps these in ANSI color codes
            elseif ($cleanLine -match "(\S+\.dll)\s+\(.*\)\s+failed with (\d+) error") {
                $projectName = $matches[1]
                $errorCount = $matches[2]
                $projectErrors += "$projectName failed with $errorCount error(s)"
            }
            # Capture generic "error:" lines from test output (infrastructure errors)
            elseif ($cleanLine -match "^\s*error:\s+(\d+)") {
                # This catches the final "error: X" summary line from MTP
                # Infrastructure errors are setup/teardown failures separate from test failures
                $infrastructureErrors += [int]$matches[1]
            }
            # Capture build errors
            elseif ($cleanLine -match "error\s+(CS\d+|MSB\d+):") {
                $buildErrors += $lineStr.Trim()
            }
            # Capture critical warnings (skip common noise)
            elseif ($cleanLine -match "warning\s+(CS\d+|MSB\d+|EFCORE\d+):" -and
                    $cleanLine -notmatch "CS8019" -and  # Unnecessary using directive
                    $cleanLine -notmatch "CS0105" -and  # Duplicate using directive
                    $cleanLine -notmatch "CS8618" -and  # Non-nullable field
                    $cleanLine -notmatch "CS8600" -and  # Converting null literal
                    $cleanLine -notmatch "CS8601" -and  # Possible null reference assignment
                    $cleanLine -notmatch "CS8602" -and  # Dereference of null reference
                    $cleanLine -notmatch "CS8603" -and  # Possible null reference return
                    $cleanLine -notmatch "CS8604" -and  # Possible null reference argument
                    $cleanLine -notmatch "CS8619" -and  # Nullability mismatch
                    $cleanLine -notmatch "CS8714" -and  # Type parameter nullability
                    $cleanLine -notmatch "CS0414" -and  # Field assigned but never used
                    $cleanLine -notmatch "EFCORE998" -and  # No DbContext classes found
                    $cleanLine -notmatch "merge-message-registries") {
                $buildWarnings += $cleanLine.Trim()
            }
        }

        # Clean up process resources
        $reader.Dispose()
        Unregister-Event -SourceIdentifier $stderrEvent.Name -ErrorAction SilentlyContinue
        Remove-Job -Id $stderrEvent.Id -Force -ErrorAction SilentlyContinue

        # Wait for process to exit (if not already killed)
        if (-not $process.HasExited) {
            $process.WaitForExit(5000) | Out-Null
            if (-not $process.HasExited) {
                try { $process.Kill($true) } catch { }
            }
        }
        $processExitCode = $process.ExitCode
        $process.Dispose()

        # Save final test's stack trace if we were capturing
        if ($currentFailedTest -and $stackTraceLines.Count -gt 0) {
            $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
        }

        # Capture any stderr content for display
        $stderrContent = $stderrBuilder.ToString().Trim()
        $crashLines += @(Select-TestProcessCrashLine -Line ($stderrContent -split "`n"))

        # Calculate elapsed time
        $endTime = Get-Date
        $totalElapsed = $endTime - $startTime
        $elapsedString = if ($totalElapsed.TotalMinutes -ge 1) {
            "{0:F0}m {1:F0}s" -f [Math]::Floor($totalElapsed.TotalMinutes), $totalElapsed.Seconds
        } else {
            "{0:F1}s" -f $totalElapsed.TotalSeconds
        }

        # Display summary
        Write-Host ""
        Write-Host "=== TEST RESULTS SUMMARY ===" -ForegroundColor Cyan
        Write-Host ""
        Write-Host "Total Duration: $elapsedString" -ForegroundColor Cyan

        # Use actual captured failed tests count (more accurate than parsed summary when fail-fast kills process)
        $actualFailedCount = $failedTests.Count
        if ($actualFailedCount -gt $totalFailed) {
            $totalFailed = $actualFailedCount
        }

        if ($failFastTriggered) {
            Write-Host ""
            Write-Host "Note: Test run was stopped early due to -FailFast" -ForegroundColor Yellow
            Write-Host ""
            Write-Host "Tests Run Before Stop: ~$totalTests" -ForegroundColor White
            Write-Host "Passed: ~$totalPassed" -ForegroundColor Green
            Write-Host "Failed: $actualFailedCount (stopped on first failure)" -ForegroundColor Red
            Write-Host "Skipped: ~$totalSkipped" -ForegroundColor Yellow
        } else {
            # Compute final totals from all available sources:
            # 1. $completedPassed/Failed/Skipped from "succeeded:/failed:/skipped:" summary lines
            # 2. $perProjectProgress from "[+N/xN/?N] Assembly.dll" progress lines (last seen per project)
            # Note: TUnit with --max-parallel-test-modules may not emit summary lines at all,
            # so we fall back to summing the last-seen progress per project.
            $progressPassed = 0; $progressFailed = 0; $progressSkipped = 0
            foreach ($proj in $perProjectProgress.Values) {
                $progressPassed += $proj.Passed
                $progressFailed += $proj.Failed
                $progressSkipped += $proj.Skipped
            }
            # Use whichever source has higher counts (completed summaries are authoritative when available)
            $finalPassed = [Math]::Max($completedPassed, $progressPassed)
            $finalFailed = [Math]::Max($completedFailed, $progressFailed)
            $finalSkipped = [Math]::Max($completedSkipped, $progressSkipped)
            $finalTotal = $finalPassed + $finalFailed + $finalSkipped

            if ($finalTotal -gt 0) {
                Write-Host ""
                Write-Host "Total Tests: $finalTotal ($($perProjectProgress.Count) projects tracked)" -ForegroundColor White
                Write-Host "Passed: $finalPassed" -ForegroundColor Green
                Write-Host "Failed: $finalFailed" -ForegroundColor $(if ($finalFailed -gt 0) { "Red" } else { "Green" })
                Write-Host "Skipped: $finalSkipped" -ForegroundColor Yellow

                # Update totals for status determination
                $totalPassed = $finalPassed
                $totalFailed = $finalFailed
                $totalSkipped = $finalSkipped

                # Executed vs declared. The executed figure is the real one: [Arguments],
                # [MethodDataSource] and [ClassDataSource] each expand one declared method into
                # several cases, so a source count is always a lower bound. Showing both makes the
                # expansion visible instead of leaving two different "test counts" in circulation.
                #
                # Wrapped in try/catch on purpose: this is a reporting nicety printed AFTER the run
                # has already succeeded, so it must never be the reason a green run exits non-zero.
                try {
                    $executedTotal = $finalPassed + $finalFailed + $finalSkipped
                    $inventoryScope = @()
                    $inventoryScope += Get-ChildItem -Path "$repoRoot/tests" -Recurse -Filter "*.csproj" -ErrorAction SilentlyContinue |
                        Where-Object { $_.Name -notmatch "AppHost" } | ForEach-Object { $_.FullName }
                    $inventoryScope += Get-ChildItem -Path "$repoRoot/samples" -Recurse -Filter "*.Tests.csproj" -ErrorAction SilentlyContinue |
                        Where-Object { $_.Name -notmatch "AppHost" } | ForEach-Object { $_.FullName }
                    $inventoryScope = @($inventoryScope | Where-Object { Test-TestProjectSelected -Path $_ -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter })

                    $declaredRows = Get-TestInventory -RepoRoot $repoRoot -ProjectPaths $inventoryScope
                    if ($declaredRows) {
                        $declaredTotal = ($declaredRows | Measure-Object -Property Methods -Sum).Sum
                        $staticCases  = ($declaredRows | Measure-Object -Property Cases -Sum).Sum
                        Write-Host ""
                        Write-Host "Executed: $executedTotal case(s) -- repo declares $declaredTotal [Test] method(s) / $staticCases static case(s) across $(@($declaredRows).Count) project(s)" -ForegroundColor Cyan
                        if ($executedTotal -lt $staticCases) {
                            Write-Host "          ($($staticCases - $executedTotal) case(s) not run in this mode -- other modes/projects hold the rest)" -ForegroundColor Gray
                        } elseif ($executedTotal -gt $staticCases) {
                            Write-Host "          (+$($executedTotal - $staticCases) beyond the static count, from runtime data sources)" -ForegroundColor Gray
                        }
                    }
                } catch {
                    Write-Host "  (test inventory unavailable: $($_.Exception.Message))" -ForegroundColor DarkGray
                }
            } else {
                Write-Host "No test results parsed" -ForegroundColor Yellow
                Write-Host ""
                Write-Host "Possible reasons:" -ForegroundColor Yellow
                Write-Host "  1. Build failed (check BUILD ERRORS section above)" -ForegroundColor Gray
                Write-Host "  2. Test filter matched zero tests (try broader pattern)" -ForegroundColor Gray
                Write-Host "  3. Project filter matched zero projects (check project name)" -ForegroundColor Gray
                Write-Host ""
                Write-Host "Try running without filters to see all tests:" -ForegroundColor Yellow
                Write-Host "  pwsh scripts/Run-Tests.ps1 -AiMode" -ForegroundColor Gray
            }
        }

        if ($projectErrors.Count -gt 0) {
            Write-Host ""
            Write-Host "=== TEST PROJECT ERRORS ($($projectErrors.Count)) ===" -ForegroundColor Red
            Write-Host ""
            $projectErrors | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
            Write-Host ""
            Write-Host "Note: These are test project-level errors (setup/teardown failures, resource issues)" -ForegroundColor Yellow
            Write-Host "      Run the specific project individually for more details" -ForegroundColor Yellow
        }

        if ($infrastructureErrors -gt 0) {
            Write-Host ""
            Write-Host "=== INFRASTRUCTURE ERRORS ($infrastructureErrors) ===" -ForegroundColor Red
            Write-Host ""
            Write-Host "MTP reported $infrastructureErrors infrastructure error(s)." -ForegroundColor Red
            Write-Host "These are setup/teardown failures or test host issues, not test failures." -ForegroundColor Yellow
            Write-Host ""
            Write-Host "Possible causes:" -ForegroundColor Yellow
            Write-Host "  - Test fixture setup/teardown exceptions" -ForegroundColor Gray
            Write-Host "  - Container startup failures (Docker issues)" -ForegroundColor Gray
            Write-Host "  - Resource cleanup errors" -ForegroundColor Gray
            Write-Host "  - Assembly loading failures" -ForegroundColor Gray
            Write-Host ""
            Write-Host "Run the test project directly for detailed error messages:" -ForegroundColor Yellow
            Write-Host "  cd tests/YourProject.Tests && dotnet run" -ForegroundColor Gray
        }

        # Display stderr if any (may contain error details not in stdout)
        if ($stderrContent) {
            Write-Host ""
            Write-Host "=== STDERR OUTPUT ===" -ForegroundColor Yellow
            Write-Host ""
            # Show first 30 lines of stderr
            $stderrLines = $stderrContent -split "`n"
            $linesToShow = [Math]::Min($stderrLines.Count, 30)
            for ($i = 0; $i -lt $linesToShow; $i++) {
                Write-Host "  $($stderrLines[$i])" -ForegroundColor Gray
            }
            if ($stderrLines.Count -gt 30) {
                Write-Host "  ... ($($stderrLines.Count - 30) more lines)" -ForegroundColor DarkGray
            }
        }

        if ($buildErrors.Count -gt 0) {
            Write-Host ""
            Write-Host "=== BUILD ERRORS ($($buildErrors.Count)) ===" -ForegroundColor Red
            $buildErrors | Select-Object -First 10 | ForEach-Object { Write-Host $_ -ForegroundColor Red }
            if ($buildErrors.Count -gt 10) {
                Write-Host "... and $($buildErrors.Count - 10) more errors" -ForegroundColor Red
            }
        }

        if ($buildWarnings.Count -gt 0) {
            Write-Host ""
            Write-Host "=== BUILD WARNINGS ($($buildWarnings.Count)) ===" -ForegroundColor Yellow
            Write-Host "(Showing first 5, filtered for relevance)" -ForegroundColor Gray
            $buildWarnings | Select-Object -First 5 | ForEach-Object { Write-Host $_ -ForegroundColor Yellow }
        }

        if ($failedTests.Count -gt 0) {
            Write-Host ""
            Write-Host "=== FAILED TESTS ($($failedTests.Count)) ===" -ForegroundColor Red
            Write-Host ""

            foreach ($testName in $failedTests) {
                Write-Host "TEST: $testName" -ForegroundColor Red
                Write-Host "----------------------------------------" -ForegroundColor DarkGray

                $details = $testDetails[$testName]

                # Show exception type if captured
                if ($details["Exception"] -ne "") {
                    Write-Host "Exception: $($details["Exception"])" -ForegroundColor Yellow
                }

                # Show error message
                if ($details["ErrorMessage"] -ne "") {
                    Write-Host "Error Message:" -ForegroundColor Yellow
                    Write-Host $details["ErrorMessage"] -ForegroundColor Gray
                }

                # Show stack trace (limit to most relevant lines)
                if ($details["StackTrace"] -ne "") {
                    Write-Host ""
                    Write-Host "Stack Trace:" -ForegroundColor Yellow
                    $stackLines = $details["StackTrace"] -split "`n"
                    # Show first 15 lines of stack trace (usually the most relevant)
                    $linesToShow = [Math]::Min($stackLines.Count, 15)
                    for ($i = 0; $i -lt $linesToShow; $i++) {
                        Write-Host "  $($stackLines[$i])" -ForegroundColor Gray
                    }
                    if ($stackLines.Count -gt 15) {
                        Write-Host "  ... ($($stackLines.Count - 15) more lines)" -ForegroundColor DarkGray
                    }
                }

                Write-Host ""
            }
        }

        Write-Host ""
    } elseif ($useVerboseLogging) {
        # Verbose logging mode: Stream all output and capture errors for structured reporting at end
        # Similar to AI mode but shows all output in real-time instead of sparse progress
        $totalTests = 0
        $totalPassed = 0
        $totalFailed = 0
        $totalSkipped = 0
        $failedTests = @()
        $testDetails = @{}
        $buildErrors = @()
        $projectErrors = @()
        $infrastructureErrors = 0
        $crashLines = @()  # Lines reporting a test process that died mid-suite (#2231)
        $currentFailedTest = $null
        $capturingStackTrace = $false
        $stackTraceLines = @()
        $startTime = Get-Date

        # Start process with redirected output
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = "dotnet"
        $psi.Arguments = $testArgs -join " "
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.WorkingDirectory = $repoRoot

        $process = [System.Diagnostics.Process]::new()
        $process.StartInfo = $psi

        # Collect stderr asynchronously
        $stderrBuilder = [System.Text.StringBuilder]::new()
        $stderrEvent = Register-ObjectEvent -InputObject $process -EventName ErrorDataReceived -Action {
            if ($EventArgs.Data) {
                $stderrBuilder.AppendLine($EventArgs.Data) | Out-Null
            }
        }

        $process.Start() | Out-Null
        $process.BeginErrorReadLine()

        $reader = $process.StandardOutput

        Write-Host ""
        Write-Host ">>> TEST OUTPUT >>>" -ForegroundColor Cyan
        Write-Host ""

        while (-not $reader.EndOfStream) {
            $lineStr = $reader.ReadLine()
            if ($null -eq $lineStr) { continue }

            # Stream ALL output in verbose mode (this is the key difference from AI mode)
            Write-Host $lineStr
            $script:runOutput.Writer.WriteLine($lineStr)

            # Strip ANSI escape sequences for reliable regex matching
            # TUnit outputs color codes (e.g., \e[31m) that break summary line parsing
            $cleanLine = $lineStr -replace '\e\[[0-9;]*m', ''
            # Checked before the parse below, which claims a line for one purpose only.
            $crashLines += @(Select-TestProcessCrashLine -Line $cleanLine)

            # Capture test counts from TUnit summary format
            # Use $cleanLine because TUnit wraps these in ANSI color codes
            if ($cleanLine -match "^\s*succeeded:\s+(\d+)\s*$") {
                $totalPassed += [int]$matches[1]
            }
            elseif ($cleanLine -match "^\s*failed:\s+(\d+)\s*$") {
                $totalFailed += [int]$matches[1]
            }
            elseif ($cleanLine -match "^\s*skipped:\s+(\d+)\s*$") {
                $totalSkipped += [int]$matches[1]
            }

            # Capture failed test names
            # Use $cleanLine because TUnit wraps "failed" in ANSI red color codes
            if ($cleanLine -match "^failed\s+([^\(]+)\s+\(") {
                if ($currentFailedTest -and $stackTraceLines.Count -gt 0) {
                    $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
                    $stackTraceLines = @()
                }

                $testName = $matches[1].Trim()
                if ($testName -notmatch "executing|DbCommand|Executed") {
                    $failedTests += $testName
                    $currentFailedTest = $testName
                    $testDetails[$testName] = @{
                        "ErrorMessage" = ""
                        "StackTrace" = ""
                        "Exception" = ""
                    }
                    $capturingStackTrace = $false

                    if ($FailFast -and -not $failFastTriggered) {
                        $failFastTriggered = $true
                        # Don't kill process in verbose mode - let it finish showing output
                    }
                }
            }
            elseif ($currentFailedTest) {
                if ($cleanLine -match "^\s*(System\.\w+Exception|TUnit\.\w+Exception|.*Exception):\s*(.+)") {
                    $testDetails[$currentFailedTest]["Exception"] = $matches[1].Trim()
                    $testDetails[$currentFailedTest]["ErrorMessage"] = $matches[2].Trim()
                }
                elseif ($cleanLine -match "^\s+at\s+[\w\.]+") {
                    $capturingStackTrace = $true
                    $stackTraceLines += $lineStr.Trim()
                }
                elseif ($capturingStackTrace) {
                    if ($cleanLine -match "^\s+at\s+" -or $cleanLine -match "^\s+in\s+.*:\s*line\s+\d+") {
                        $stackTraceLines += $lineStr.Trim()
                    }
                    else {
                        $capturingStackTrace = $false
                        if ($stackTraceLines.Count -gt 0) {
                            $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
                            $stackTraceLines = @()
                        }
                    }
                }
            }
            elseif ($cleanLine -match "(\S+\.dll)\s+\(.*\)\s+failed with (\d+) error") {
                $projectName = $matches[1]
                $errorCount = $matches[2]
                $projectErrors += "$projectName failed with $errorCount error(s)"
            }
            elseif ($cleanLine -match "^\s*error:\s+(\d+)") {
                $infrastructureErrors += [int]$matches[1]
            }
            elseif ($cleanLine -match "error\s+(CS\d+|MSB\d+):") {
                $buildErrors += $cleanLine.Trim()
            }
        }

        # Clean up
        $reader.Dispose()
        Unregister-Event -SourceIdentifier $stderrEvent.Name -ErrorAction SilentlyContinue
        Remove-Job -Id $stderrEvent.Id -Force -ErrorAction SilentlyContinue

        if (-not $process.HasExited) {
            $process.WaitForExit(5000) | Out-Null
        }
        $processExitCode = $process.ExitCode
        $process.Dispose()

        if ($currentFailedTest -and $stackTraceLines.Count -gt 0) {
            $testDetails[$currentFailedTest]["StackTrace"] = $stackTraceLines -join "`n"
        }

        $stderrContent = $stderrBuilder.ToString().Trim()
        $crashLines += @(Select-TestProcessCrashLine -Line ($stderrContent -split "`n"))

        Write-Host ""
        Write-Host "<<< END TEST OUTPUT <<<" -ForegroundColor Cyan

        # Calculate elapsed time
        $endTime = Get-Date
        $totalElapsed = $endTime - $startTime
        $elapsedString = if ($totalElapsed.TotalMinutes -ge 1) {
            "{0:F0}m {1:F0}s" -f [Math]::Floor($totalElapsed.TotalMinutes), $totalElapsed.Seconds
        } else {
            "{0:F1}s" -f $totalElapsed.TotalSeconds
        }

        $totalTests = $totalPassed + $totalFailed + $totalSkipped

        # Display structured summary
        Write-Host ""
        Write-Host "=====================================" -ForegroundColor Cyan
        Write-Host "  TEST RESULTS SUMMARY" -ForegroundColor Cyan
        Write-Host "=====================================" -ForegroundColor Cyan
        Write-Host ""
        Write-Host "Duration: $elapsedString" -ForegroundColor White
        Write-Host "Total Tests: $totalTests" -ForegroundColor White
        Write-Host "Passed: $totalPassed" -ForegroundColor Green
        Write-Host "Failed: $totalFailed" -ForegroundColor $(if ($totalFailed -gt 0) { "Red" } else { "Green" })
        Write-Host "Skipped: $totalSkipped" -ForegroundColor Yellow

        if ($buildErrors.Count -gt 0) {
            Write-Host ""
            Write-Host "BUILD ERRORS ($($buildErrors.Count)):" -ForegroundColor Red
            $buildErrors | Select-Object -First 10 | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        }

        if ($projectErrors.Count -gt 0) {
            Write-Host ""
            Write-Host "PROJECT ERRORS ($($projectErrors.Count)):" -ForegroundColor Red
            $projectErrors | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
        }

        if ($failedTests.Count -gt 0) {
            Write-Host ""
            Write-Host "FAILED TESTS ($($failedTests.Count)):" -ForegroundColor Red
            foreach ($testName in $failedTests) {
                Write-Host ""
                Write-Host "  ✗ $testName" -ForegroundColor Red
                $details = $testDetails[$testName]
                if ($details["Exception"]) {
                    Write-Host "    Exception: $($details["Exception"])" -ForegroundColor Yellow
                }
                if ($details["ErrorMessage"]) {
                    Write-Host "    Message: $($details["ErrorMessage"])" -ForegroundColor Gray
                }
            }
        }

        if ($stderrContent) {
            Write-Host ""
            Write-Host "STDERR:" -ForegroundColor Yellow
            $stderrContent -split "`n" | Select-Object -First 20 | ForEach-Object { Write-Host "  $_" -ForegroundColor Gray }
        }

        # Emit AI instructions if there are failures (only when running standalone, not from Run-PR)
        if (($failedTests.Count -gt 0 -or $buildErrors.Count -gt 0) -and -not $NoHeader) {
            Write-AiInstructions -Type TestFailure
        }

        Write-Host ""
    } else {
        # Normal mode: Pass through to native MTP output with built-in progress
        # Tee output for failure detection (dotnet test may return 0 despite test failures)
        & dotnet @testArgs | Tee-Object -Variable _testOutput
        $script:_normalModeOutput = $_testOutput -join "`n"
        $script:runOutput.Writer.WriteLine($script:_normalModeOutput)
        # The totals the run history records, from the platform's summary of each module: this mode does not parse
        # the output as it goes, and left unset they stopped every run under strict mode (ScriptHalted).
        $totalPassed = 0; $totalFailed = 0; $totalSkipped = 0; $failedTests = @()
        foreach ($m in [regex]::Matches($script:_normalModeOutput, '(?m)^\s*(succeeded|failed|skipped):\s*(\d+)\s*$')) {
            switch ($m.Groups[1].Value) {
                'succeeded' { $totalPassed += [int]$m.Groups[2].Value }
                'failed' { $totalFailed += [int]$m.Groups[2].Value }
                'skipped' { $totalSkipped += [int]$m.Groups[2].Value }
            }
        }
    }

    Move-ModuleTestResult -ResultsRoot $script:moduleResultsRoot -ModulePath $script:testModulePaths | Out-Null

    # The tests each stalled module was still running, in the run's own output (#2733).
    Show-StalledTestReport -HangDumpTimeout $HangDumpTimeout -ResultsDirectory $script:stalledTestReportDirectory | Out-Null

    # Check exit code (also consider projectErrors in AI mode since they may not affect LASTEXITCODE)
    if ($useAiOutput -or $useVerboseLogging) {
        # In AI/Verbose mode, check captured errors AND process exit code as safety net
        # Note: dotnet test returns 0 on success, non-zero on failure
        # Exit code 8 = all tests skipped (TUnit), not treated as failure
        #
        # Infrastructure errors (cleanup/teardown issues) are only treated as fatal if tests also failed or
        # none passed: the .NET test platform can exit non-zero when its named pipe breaks during cleanup.
        # A crashed test process is never that noise (#2231): it reports the same shape (a non-zero exit,
        # no failed test, one `error:`), but every test after the crash never ran. The rules live in
        # scripts/lib/TestRunVerdict.psm1.
        $verdict = Get-TestRunVerdict -ExitCode $processExitCode -Passed $totalPassed -Failed $totalFailed `
            -InfrastructureErrors $infrastructureErrors -FailFastTriggered $failFastTriggered `
            -ProjectErrorCount $projectErrors.Count -BuildErrorCount $buildErrors.Count -CrashLines $crashLines
        $hasErrors = $verdict.HasErrors
        $hasTestFailures = $verdict.HasTestFailures

        if ($verdict.Crashed) {
            Write-TestProcessCrash -Verdict $verdict -Passed $totalPassed
        } elseif ($verdict.CleanupNoise) {
            # Infrastructure errors with passing tests - warn but don't fail
            Write-Host ""
            Write-Host "WARNING: $infrastructureErrors infrastructure error(s) during cleanup (all tests passed)" -ForegroundColor Yellow
            Write-Host "         This is typically Docker container cleanup noise and does not affect test results." -ForegroundColor DarkYellow
        }
    } else {
        # Check both exit code AND output for failures
        # dotnet test with --max-parallel-test-modules can return 0 despite test module failures
        $hasErrors = $LASTEXITCODE -ne 0
        if (-not $hasErrors -and $script:_normalModeOutput) {
            if ($script:_normalModeOutput -match "failed with \d+ error" -or
                $script:_normalModeOutput -match "^\s*failed:\s+[1-9]") {
                $hasErrors = $true
                Write-Host ""
                Write-Host "WARNING: dotnet test returned exit code 0 but output contains test failures" -ForegroundColor Yellow
            }
        }
    }

    Complete-RunOutput -RunOutput $script:runOutput -Failed $hasErrors -StandardError $stderrContent

    # --- Coverage Report Generation (skipped when Run-PR handles it separately) ---
    if ($Coverage -and -not $NoReport) {
        Write-Host ""
        Write-Host "Generating coverage report..." -ForegroundColor Cyan

        # Auto-install reportgenerator: try local manifest first, fall back to global
        $rgInstalled = dotnet tool list -g 2>$null | Select-String "dotnet-reportgenerator-globaltool"
        $rgLocal = dotnet tool list 2>$null | Select-String "dotnet-reportgenerator-globaltool"
        if (-not $rgInstalled -and -not $rgLocal) {
            Write-Host "Installing reportgenerator..." -ForegroundColor Yellow
            dotnet tool restore 2>&1 | Out-Null
            $rgLocal = dotnet tool list 2>$null | Select-String "dotnet-reportgenerator-globaltool"
            if (-not $rgLocal) {
                dotnet tool install -g dotnet-reportgenerator-globaltool 2>&1 | Out-Null
            }
        }

        # Find all cobertura XML files from test output
        # Same staleness guard as the primary call site above: only count cobertura files this
        # run produced, or the report merges every run still sitting in TestResults.
        $coberturaFiles = @(Get-ChildItem -Path (Join-Path $repoRoot "tests") -Filter "*.cobertura.xml" -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match "bin[/\\]$Configuration[/\\]$($script:FrameworkPattern)[/\\]TestResults" -and
                           $_.LastWriteTimeUtc -ge $script:runStartTime })

        if ($coberturaFiles.Count -gt 0) {
            $coverageResult = Invoke-CoverageReport -RepoRoot $repoRoot -CoberturaFiles $coberturaFiles -RunWasPartial ($hasTestFailures)
            $coveragePct = $coverageResult.CoveragePct
            $totalLines = $coverageResult.TotalLines
            $totalCovered = $coverageResult.TotalCovered
            $htmlReport = $coverageResult.HtmlReport
        } else {
            Write-Host "No cobertura XML files found. Ensure tests ran with --coverage." -ForegroundColor Yellow
        }
    }

    # Calculate run duration
    $runDuration = ([DateTime]::UtcNow - $script:runStartTime).TotalSeconds

    # Calculate coverage percentage if available
    $coveragePct = $null
    if ($Coverage -and $totalLines -gt 0) {
        $coveragePct = [math]::Round(($totalCovered / $totalLines) * 100, 2)
    }

    # Write history entry
    $historyEntry = @{
        mode        = $Mode
        duration_s  = [math]::Round($runDuration, 1)
        total       = $totalPassed + $totalFailed + $totalSkipped
        passed      = $totalPassed
        failed      = $totalFailed
        skipped     = $totalSkipped
    }
    if ($null -ne $coveragePct) { $historyEntry["coverage_pct"] = $coveragePct }
    if ($failedTests.Count -gt 0) { $historyEntry["failed_tests"] = @($failedTests) }
    $histFile = Join-Path $PSScriptRoot ".." "logs" "test-runs.jsonl"
    Write-HistoryEntry -FilePath $histFile -Entry $historyEntry

    # Stop tee logging
    if ($LogFile) { Stop-TeeLogging }

    # JSON output mode
    if ($OutputFormat -eq "Json") {
        $jsonResult = @{
            status       = if (-not $hasErrors) { "passed" } else { "failed" }
            mode         = $Mode
            duration_s   = [math]::Round($runDuration, 1)
            total        = $totalPassed + $totalFailed + $totalSkipped
            passed       = $totalPassed
            failed       = $totalFailed
            skipped      = $totalSkipped
            failed_tests = @($failedTests)
        }
        if ($null -ne $coveragePct) { $jsonResult["coverage_pct"] = $coveragePct }
        if ($Coverage) {
            $htmlReport = Join-Path (Join-Path $repoRoot "coverage-report") "index.html"
            if (Test-Path $htmlReport) { $jsonResult["coverage_report"] = $htmlReport }
        }
        ConvertTo-JsonResult -Result $jsonResult
        exit $(if (-not $hasErrors) { 0 } else { 1 })
    }

    if (-not $hasErrors) {
        if ($useAiOutput) {
            Write-Host "=== STATUS: ALL TESTS PASSED ===" -ForegroundColor Green
        } else {
            Write-Host ""
            Write-Host "=====================================" -ForegroundColor Green
            Write-Host "  All tests passed!" -ForegroundColor Green
            Write-Host "=====================================" -ForegroundColor Green
        }
        exit 0
    } else {
        if ($useAiOutput) {
            Write-Host "=== STATUS: TESTS FAILED OR BUILD ERRORS ===" -ForegroundColor Red
        } else {
            Write-Host ""
            Write-Host "=====================================" -ForegroundColor Red
            Write-Host "  Some tests failed or build errors occurred" -ForegroundColor Red
            Write-Host "=====================================" -ForegroundColor Red
        }
        exit 1
    }

} finally {
    # A run that ended before the move above (an interrupt, a failure inside the run) still leaves each module's
    # results beside its DLL. Set only once the test command was built; the move does nothing a second time.
    if ($script:moduleResultsRoot) {
        try { Move-ModuleTestResult -ResultsRoot $script:moduleResultsRoot -ModulePath $script:testModulePaths | Out-Null }
        catch { Write-Warning "Could not move the test modules' results beside their DLLs: $_" }
    }

    # The stall report settings the calling shell had before the run (#2733).
    Restore-StalledTestReportEnvironment -Saved $script:stalledTestReportEnvironment

    # -FullCleanup removes every Whizbang test container and reaper after the run, and prunes (#2952). Without it the
    # run removes none: other runs on this machine may be using them. Does nothing where there is no docker at all.
    if ($FullCleanup) {
        if (-not $useAiOutput) {
            Write-Host ""
            Write-Host "Cleaning up ALL test containers (-FullCleanup)..." -ForegroundColor Yellow
        }
        Invoke-FullTestContainerCleanup
        if (-not $useAiOutput) {
            Write-Host "Container cleanup complete." -ForegroundColor Green
        }
    }

    Pop-Location
}

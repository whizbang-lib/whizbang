# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

# The runner's half of the stalled-test report (#2733).
#
# The testing platform's hang dump ends a test module that has made no progress for its timeout and prints the tests
# still running, but only after it has named the dump file. Naming it can throw (a BadImageFormatException reading the
# entry assembly's attributes, seen with coverage, the TRX report and the crash dump on together), and the module then
# aborts with no list, no dump and no TRX. So every test module also reports its own stalls (tests/StalledTestReport.cs):
# after a quiet period with no test starting or finishing it writes the tests still running to
# <module>_<pid>_stalled.log. Run-Tests.ps1 turns that on with half the hang dump timeout, so the report is written
# while the hung test still runs, and prints the reports once the run ends.

$script:AfterVariable = 'WHIZBANG_STALLED_TEST_REPORT_AFTER'
$script:DirectoryVariable = 'WHIZBANG_STALLED_TEST_REPORT_DIRECTORY'
$script:ReportFilter = '*_stalled.log'

<#
.SYNOPSIS
    The environment that turns the test modules' stall report on for a run with a hang dump, or off for one without.
.DESCRIPTION
    Returns the variables to set, in order. With a hang dump timeout (a whole number of s, m or h, as Run-Tests.ps1
    accepts it) the report fires after half of it, in seconds and at least one, and writes to ResultsDirectory. Without
    one both variables are empty, so a value the calling shell had set is cleared rather than inherited.
#>
function Get-StalledTestReportEnvironment {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param([AllowEmptyString()] [string]$HangDumpTimeout, [Parameter(Mandatory)] [string]$ResultsDirectory)

    if (-not $HangDumpTimeout) {
        return [ordered]@{ $script:AfterVariable = $null; $script:DirectoryVariable = $null }
    }
    if ($HangDumpTimeout -notmatch '^([1-9][0-9]*)([smh])$') {
        throw "'$HangDumpTimeout' is not a whole number of seconds, minutes or hours, such as 10m."
    }
    $seconds = [long]$Matches[1] * @{ s = 1; m = 60; h = 3600 }[$Matches[2]]
    [ordered]@{
        $script:AfterVariable     = "$([Math]::Max(1, [Math]::Floor($seconds / 2)))s"
        $script:DirectoryVariable = $ResultsDirectory
    }
}

<#
.SYNOPSIS
    Removes the stall reports an earlier run left in ResultsDirectory, so the run prints only its own.
#>
function Remove-StalledTestReport {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)] [string]$ResultsDirectory)

    if (-not (Test-Path -LiteralPath $ResultsDirectory -PathType Container)) { return }
    foreach ($report in Get-ChildItem -LiteralPath $ResultsDirectory -Filter $script:ReportFilter -File) {
        if ($PSCmdlet.ShouldProcess($report.FullName, 'Remove stall report')) {
            Remove-Item -LiteralPath $report.FullName -Force
        }
    }
}

<#
.SYNOPSIS
    Prints every stall report the test modules wrote to ResultsDirectory and returns their paths.
#>
function Write-StalledTestReport {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory)] [string]$ResultsDirectory)

    if (-not (Test-Path -LiteralPath $ResultsDirectory -PathType Container)) { return }
    foreach ($report in Get-ChildItem -LiteralPath $ResultsDirectory -Filter $script:ReportFilter -File | Sort-Object Name) {
        Write-Host ''
        Write-Host "=== A test module stopped making progress; the tests it was still running ($($report.Name)) ===" -ForegroundColor Red
        Get-Content -LiteralPath $report.FullName | ForEach-Object { Write-Host $_ }
        $report.FullName
    }
}

<#
.SYNOPSIS
    Turns the test modules' stall report on for a run with a hang dump, or off for one without, and returns the
    caller's settings for Restore-StalledTestReportEnvironment.
.DESCRIPTION
    With a hang dump the report fires after half its timeout, writing to ResultsDirectory, and the reports an earlier
    run left there are removed so the run prints only its own. Without one the report is off, even when the calling
    shell had it on.
#>
function Enable-StalledTestReport {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param([AllowEmptyString()] [string]$HangDumpTimeout, [Parameter(Mandatory)] [string]$ResultsDirectory)

    $saved = @{}
    foreach ($setting in (Get-StalledTestReportEnvironment -HangDumpTimeout $HangDumpTimeout -ResultsDirectory $ResultsDirectory).GetEnumerator()) {
        $saved[$setting.Key] = [Environment]::GetEnvironmentVariable($setting.Key)
        [Environment]::SetEnvironmentVariable($setting.Key, $setting.Value)
    }
    if ($HangDumpTimeout) {
        Remove-StalledTestReport -ResultsDirectory $ResultsDirectory
    }
    $saved
}

<#
.SYNOPSIS
    Prints the stall reports of a run with a hang dump (Write-StalledTestReport); a run without one wrote none.
#>
function Show-StalledTestReport {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([AllowEmptyString()] [string]$HangDumpTimeout, [Parameter(Mandatory)] [string]$ResultsDirectory)

    if ($HangDumpTimeout) {
        Write-StalledTestReport -ResultsDirectory $ResultsDirectory
    }
}

<#
.SYNOPSIS
    Puts back the settings Enable-StalledTestReport returned; a setting the caller did not have is removed.
#>
function Restore-StalledTestReportEnvironment {
    [CmdletBinding()]
    param([Parameter(Mandatory)] [AllowEmptyCollection()] [hashtable]$Saved)

    foreach ($setting in $Saved.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($setting.Key, $setting.Value)
    }
}

Export-ModuleMember -Function Get-StalledTestReportEnvironment, Remove-StalledTestReport, Write-StalledTestReport, Enable-StalledTestReport, Show-StalledTestReport, Restore-StalledTestReportEnvironment

# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

# The full output of a failed test run, on disk (#3235). Run-Tests.ps1 shows a cut-down view of a failure, built from the
# shapes of output it knows; a failure in any other shape (an error outside every test, a module that wrote no TRX) was
# cut away with the rest. So a failed run's output is kept whole in a file, and the summary names the file.

$script:Suffix = '_failed-output.log'

# <name>_<UTC time>_<process id>_failed-output.log, so runs side by side never share a file.
function Get-FailedOutputPath([string]$Directory, [string]$Name) {
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    $stamp = [datetime]::UtcNow.ToString('yyyyMMdd-HHmmss', [cultureinfo]::InvariantCulture)
    return Join-Path $Directory "${Name}_${stamp}_$PID$script:Suffix"
}

<#
.SYNOPSIS
    Writes a failed project's full output to a file in Directory and returns the file's path.
#>
function Save-FailedTestOutput {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string]$Directory,
        [Parameter(Mandatory)] [string]$Name,
        [Parameter(Mandatory)] [AllowEmptyString()] [string]$Output
    )
    $path = Get-FailedOutputPath $Directory $Name
    [System.IO.File]::WriteAllText($path, $Output)
    return $path
}

<#
.SYNOPSIS
    Opens the file a streamed run's output is written to line by line, so a run stopped partway keeps what it printed.
    Pass the result to Complete-RunOutput.
#>
function Start-RunOutput {
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string]$Directory)
    $path = Get-FailedOutputPath $Directory 'run-tests'
    $writer = [System.IO.StreamWriter]::new($path)
    $writer.AutoFlush = $true
    return [pscustomobject]@{ Path = $path; Writer = $writer }
}

<#
.SYNOPSIS
    Closes a streamed run's output file after adding what the run wrote to standard error. Removes the file of a run
    that passed, and names the file of one that failed.
#>
function Complete-RunOutput {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [pscustomobject]$RunOutput,
        [Parameter(Mandatory)] [bool]$Failed,
        [string]$StandardError
    )
    if ($StandardError) { $RunOutput.Writer.WriteLine("--- standard error ---`n$StandardError") }
    $RunOutput.Writer.Dispose()
    if ($Failed) {
        Write-Host "Full output of the failed run: $($RunOutput.Path)" -ForegroundColor Yellow
    } else {
        Remove-Item -LiteralPath $RunOutput.Path
    }
}

Export-ModuleMember -Function Save-FailedTestOutput, Start-RunOutput, Complete-RunOutput

# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

# Reads what `dotnet msbuild <project> -getProperty:... -getItem:...` printed, for checks that read every project the
# way the build does (.github/scripts/tests/DefaultTestTimeout.Tests.ps1, #2733). MSBuild prints the evaluation as JSON
# on standard output. Anything it writes to standard error, or prints on standard output before the JSON, is not part of
# it: parsing the two together failed in the CI job with a JSON error that named no project.

<#
.SYNOPSIS
    One project's evaluation: its WhizbangTestType and the full path of every file it compiles.
.DESCRIPTION
    Output is what `& dotnet msbuild ... 2>&1` returned: standard output as strings, standard error as ErrorRecords.
    The JSON starts at the first standard output line that opens with '{'. A failed evaluation, no JSON, or JSON that
    does not parse throws a message naming Project and quoting what MSBuild printed.
#>
function ConvertFrom-ProjectEvaluation {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)] [string]$Project,
        [Parameter(Mandatory)] [int]$ExitCode,
        [AllowEmptyCollection()] [object[]]$Output = @()
    )

    $standardOutput = @($Output | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] } | ForEach-Object { [string]$_ })
    $printed = ($Output | ForEach-Object { [string]$_ }) -join "`n"
    if ($ExitCode -ne 0) {
        throw "MSBuild could not evaluate $Project (exit $ExitCode):`n$printed"
    }

    $start = [array]::FindIndex([string[]]$standardOutput, [Predicate[string]] { param($line) $line.TrimStart().StartsWith('{') })
    if ($start -lt 0) {
        throw "MSBuild evaluated $Project but printed no evaluation JSON:`n$printed"
    }
    try {
        $json = ($standardOutput[$start..($standardOutput.Count - 1)] -join "`n") | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "MSBuild's evaluation of $Project is not JSON ($($_.Exception.Message)):`n$printed"
    }

    [pscustomobject]@{
        Project  = $Project
        Type     = [string]$json.Properties.WhizbangTestType
        Compiled = @($json.Items.Compile | Where-Object { $_ } | ForEach-Object { [System.IO.Path]::GetFullPath($_.FullPath) })
    }
}

Export-ModuleMember -Function ConvertFrom-ProjectEvaluation

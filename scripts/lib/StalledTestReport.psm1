# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

# Not yet implemented (#2733).

function Get-StalledTestReportEnvironment {
    [CmdletBinding()]
    [OutputType([System.Collections.Specialized.OrderedDictionary])]
    param([AllowEmptyString()] [string]$HangDumpTimeout, [Parameter(Mandatory)] [string]$ResultsDirectory)
    [ordered]@{}
}

function Remove-StalledTestReport {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)] [string]$ResultsDirectory)
}

function Write-StalledTestReport {
    [CmdletBinding()]
    [OutputType([string[]])]
    param([Parameter(Mandatory)] [string]$ResultsDirectory)
}

Export-ModuleMember -Function Get-StalledTestReportEnvironment, Remove-StalledTestReport, Write-StalledTestReport

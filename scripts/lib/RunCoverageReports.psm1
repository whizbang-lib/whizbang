# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

# Which coverage reports a coverage gate counts (#3235), and which Run-PR.ps1's coverage report merges (#3333).
#
# A test module writes its coverage to bin/<config>/<framework>/TestResults beside its DLL, and nothing removes the
# reports of earlier runs. A gate over a working tree therefore has to know which run it is checking: Run-Tests.ps1
# records the start of every run that collects coverage in TestResults/coverage-run-started.txt, and a report collected
# before that is left out.
#
# Reports copied out of a tree are another matter: CI's artifacts, and the reports gathered from several build servers
# into one directory. They are one run's by construction, their file times say only when they were copied, and the
# machines' clocks differ, so every one of them is counted. The layout below the directory they were gathered in is the
# tree's own, so what tells the two apart is where that layout starts: at the repository's root, or below a directory of
# its own (coverage/tests/..., .covin/<leg>/tests/...). A module's DLL beside TestResults, which is never copied with the
# reports, also marks a tree, and is all there is to go by outside a repository.

$script:RunStartFile = 'coverage-run-started.txt'

<#
.SYNOPSIS
    Records when a run that collects coverage started, for Select-CoverageReport.
#>
function Write-CoverageRunStart {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string]$RepoRoot,
        [Parameter(Mandatory)] [datetime]$StartedUtc
    )
    $dir = Join-Path $RepoRoot 'TestResults'
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Set-Content -LiteralPath (Join-Path $dir $script:RunStartFile) -Value $StartedUtc.ToUniversalTime().ToString('o', [cultureinfo]::InvariantCulture)
}

# The recorded start of the last coverage run in the tree $Path is in, or $null.
function Get-CoverageRunStart([string]$Path) {
    for ($dir = [System.IO.Path]::GetFullPath($Path); $dir; $dir = [System.IO.Path]::GetDirectoryName($dir)) {
        $file = [System.IO.Path]::Combine($dir, 'TestResults', $script:RunStartFile)
        if (Test-Path -LiteralPath $file) {
            return [datetime]::Parse((Get-Content -LiteralPath $file -Raw).Trim(), [cultureinfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind)
        }
    }
    return $null
}

# Whether a report lies where its test module wrote it: in TestResults beside the module's DLL, or in
# bin/<configuration>/<framework>/TestResults of a project under the repository's tests/ or samples/, where every test
# project is. The second holds when the module is gone, which a clean or a removed project leaves behind (#3362).
function Test-ReportInPlace([System.IO.FileInfo]$Report) {
    if ($Report.Directory.Name -ne 'TestResults') { return $false }
    if (@(Get-ChildItem -LiteralPath $Report.Directory.Parent.FullName -Filter '*.dll' -File).Count -gt 0) { return $true }
    for ($dir = $Report.Directory; $dir; $dir = $dir.Parent) {
        # A directory in a clone, a file in a worktree.
        if (Test-Path -LiteralPath (Join-Path $dir.FullName '.git')) {
            return [System.IO.Path]::GetRelativePath($dir.FullName, $Report.Directory.FullName) -match '^(tests|samples)[/\\](.+[/\\])?bin[/\\][^/\\]+[/\\][^/\\]+[/\\]TestResults$'
        }
    }
    return $false
}

# When a report was collected: the time the collector wrote in a Cobertura report, in whole seconds, which survives a
# copy; the file's own time for a report without one (every binary report).
function Get-CollectedUtc([System.IO.FileInfo]$Report) {
    if ($Report.Name.EndsWith('.xml', [System.StringComparison]::OrdinalIgnoreCase)) {
        $head = (Get-Content -LiteralPath $Report.FullName -TotalCount 5) -join ' '
        if ($head -match '<coverage\b[^>]*\stimestamp="(\d+)"') {
            return [System.DateTimeOffset]::FromUnixTimeSeconds([long]$Matches[1]).UtcDateTime
        }
    }
    return $Report.LastWriteTimeUtc
}

# The full paths of the reports collected before a run that started at $StartUtc. The collector writes whole seconds, so
# a report of the run's first second would otherwise read as older than the run.
function Get-EarlierReport([System.IO.FileInfo[]]$Reports, [datetime]$StartUtc) {
    $from = $StartUtc.AddTicks(-($StartUtc.Ticks % [timespan]::TicksPerSecond))
    return @($Reports | Where-Object { (Get-CollectedUtc $_) -lt $from } | ForEach-Object { $_.FullName })
}

<#
.SYNOPSIS
    The coverage reports under CoverageRoot a gate counts: Cobertura (*.cobertura.xml) and Binary (*.coverage) full
    paths, LeftOut (how many an earlier run left), and RunStartedUtc ($null when no report needed it).
.DESCRIPTION
    A report still where its test module wrote it is counted when it was collected since RunStartedUtc, by default the
    start Run-Tests.ps1 recorded in the tree. Any other report was gathered there on purpose and is counted.

    Throws rather than let a gate report a number that may mix runs: when a tree's reports cannot be tied to a run,
    when all of them are older than the run, and when a module has more binary reports of the run than Cobertura ones,
    which a copy of the whole tree does by giving every file a new time.
#>
function Select-CoverageReport {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string]$CoverageRoot,
        [Nullable[datetime]]$RunStartedUtc
    )

    $cobertura = @(Get-ChildItem -Path $CoverageRoot -Recurse -Filter '*.cobertura.xml' -File)
    $binary = @(Get-ChildItem -Path $CoverageRoot -Recurse -Filter '*.coverage' -File)
    $inPlace = @($cobertura + $binary | Where-Object { Test-ReportInPlace $_ } | ForEach-Object { $_.FullName })
    if ($inPlace.Count -eq 0) {
        return [pscustomobject]@{ Cobertura = @($cobertura | ForEach-Object FullName); Binary = @($binary | ForEach-Object FullName); LeftOut = 0; RunStartedUtc = $null }
    }

    $start = if ($null -ne $RunStartedUtc) { $RunStartedUtc.ToUniversalTime() } else { Get-CoverageRunStart (Resolve-Path -LiteralPath $CoverageRoot).ProviderPath }
    if ($null -eq $start) {
        throw "$($inPlace.Count) coverage report(s) under '$CoverageRoot' lie where their test modules wrote them, beside every other run's, and nothing says which run is being checked. Run the tests with scripts/Run-Tests.ps1 -ModuleCoverage, which records it, or pass -RunStartedUtc <when the run started>."
    }

    $old = [System.Collections.Generic.HashSet[string]]::new([string[]]@(
            Get-EarlierReport @($cobertura + $binary | Where-Object { $_.FullName -in $inPlace }) $start))
    $keptCobertura = @($cobertura | Where-Object { -not $old.Contains($_.FullName) })
    $keptBinary = @($binary | Where-Object { -not $old.Contains($_.FullName) })
    $when = $start.ToString('u', [cultureinfo]::InvariantCulture)
    if ($cobertura.Count -gt 0 -and $keptCobertura.Count -eq 0) {
        throw "Every Cobertura report under '$CoverageRoot' is older than the run being checked, which started at $when. Run the tests with coverage again, or pass -RunStartedUtc for the run you mean."
    }
    foreach ($module in ($keptBinary | Where-Object { $_.FullName -in $inPlace } | Group-Object DirectoryName)) {
        $reports = @($keptCobertura | Where-Object { $_.DirectoryName -eq $module.Name }).Count
        if ($module.Count -gt $reports) {
            throw "'$($module.Name)' has $($module.Count) binary report(s) but $reports Cobertura report(s) of the run that started at $when, so some binary report is another run's (a copied tree gives every file a new time). Delete that directory's reports and run the tests with coverage again."
        }
    }
    return [pscustomobject]@{ Cobertura = @($keptCobertura | ForEach-Object FullName); Binary = @($keptBinary | ForEach-Object FullName); LeftOut = $old.Count; RunStartedUtc = $start }
}

<#
.SYNOPSIS
    The Cobertura reports the run that started at RunStartedUtc left under TestsRoot, a working tree's tests directory:
    their full paths, and LeftOut (how many reports earlier runs left).
.DESCRIPTION
    For a script that has just run the tests and so knows the run's start and that it collected coverage. Every report
    here is some run's, never one gathered on purpose, so each is judged by when it was collected, also one whose module
    a clean deleted since. The framework and configuration a report was built for do not matter.

    Throws when the run left no Cobertura report: its coverage is unknown, not fine.
#>
function Get-RunCoberturaReport {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string]$TestsRoot,
        [Parameter(Mandatory)] [datetime]$RunStartedUtc
    )
    $start = $RunStartedUtc.ToUniversalTime()
    $reports = @(Get-ChildItem -LiteralPath $TestsRoot -Recurse -Filter '*.cobertura.xml' -File)
    $earlier = @(Get-EarlierReport $reports $start)
    $picked = @($reports | ForEach-Object FullName | Where-Object { $_ -notin $earlier })
    if ($picked.Count -eq 0) {
        $when = $start.ToString('u', [cultureinfo]::InvariantCulture)
        throw "The test run that started at $when collected coverage but left no Cobertura report under '$TestsRoot' ($($earlier.Count) report(s) there are older)."
    }
    return [pscustomobject]@{ Cobertura = $picked; LeftOut = $earlier.Count }
}

Export-ModuleMember -Function Write-CoverageRunStart, Select-CoverageReport, Get-RunCoberturaReport

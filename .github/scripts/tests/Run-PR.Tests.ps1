# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The Coverage Report step of scripts/Run-PR.ps1 (#3333). It merged every report under bin/Debug/net10.0, so earlier
# runs' reports counted, this run's own (built for another framework) did not, and a run that left no report passed.
#
# The real script and its real modules run here over a small tree. Only what they start is fake: Run-Tests.ps1 leaves
# the reports a test names, and reportgenerator merges the reports it is given the way the real one does.

BeforeDiscovery {
  # The fake reportgenerator is started by name through its #! line, which Windows does not read.
  $script:NoPosixShell = $IsWindows
}

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Pwsh = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
  $script:Yesterday = [datetime]::UtcNow.AddDays(-1)

  # Leaves a Cobertura report of a 10-line file, $Covered of whose lines ran, as fake Run-Tests.ps1 and tests both do.
  $script:ReportHelper = @'
function New-Report([string]$Tree, [string]$Framework, [string]$Name, [int]$Covered, [datetime]$CollectedUtc) {
  $dir = Join-Path $Tree 'tests' 'A.Tests' 'bin' 'Debug' $Framework 'TestResults'
  New-Item -ItemType Directory -Force -Path $dir | Out-Null
  Set-Content -LiteralPath (Join-Path (Split-Path -Parent $dir) 'A.Tests.dll') -Value ''
  $lines = (1..10 | ForEach-Object { "<line number=`"$_`" hits=`"$([int]($_ -le $Covered))`" />" }) -join ''
  $path = Join-Path $dir "$Name.cobertura.xml"
  Set-Content -LiteralPath $path -Value "<coverage timestamp=`"$([System.DateTimeOffset]::new($CollectedUtc).ToUnixTimeSeconds())`"><class filename=`"$Name.cs`"><lines>$lines</lines></class></coverage>"
  (Get-Item -LiteralPath $path).LastWriteTimeUtc = $CollectedUtc
}
'@
  . ([scriptblock]::Create($ReportHelper))

  # A repository holding the real Run-PR.ps1, whose Run-Tests.ps1 runs $Suites[<mode>]. Returns its path.
  function New-PrTree([hashtable]$Suites) {
    $tree = Join-Path $TestDrive ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path (Join-Path $tree 'scripts'), (Join-Path $tree 'bin'), (Join-Path $tree 'tests') | Out-Null
    Copy-Item -LiteralPath (Join-Path $Root 'scripts' 'Run-PR.ps1') -Destination (Join-Path $tree 'scripts')
    Copy-Item -LiteralPath (Join-Path $Root 'scripts' 'lib') -Destination (Join-Path $tree 'scripts') -Recurse

    # Like the real one, it records its own start, so the record names only the last suite's.
    $cases = ($Suites.Keys | ForEach-Object { "  '$_' { $($Suites[$_]) }" }) -join "`n"
    Set-Content -LiteralPath (Join-Path $tree 'scripts' 'Run-Tests.ps1') -Value (@'
$Tree = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'lib' 'RunCoverageReports.psm1') -Force
Write-CoverageRunStart -RepoRoot $Tree -StartedUtc ([datetime]::UtcNow)
'@ + "`n$ReportHelper`nswitch (`$args[1]) {`n$cases`n}`nexit 0`n")

    # The arguments go through a file: pwsh would split each -name:value one in two.
    $generator = Join-Path $tree 'bin' 'reportgenerator'
    Set-Content -LiteralPath $generator -Value "#!/bin/sh`nprintf '%s\n' `"`$@`" > `"`$0.args`"`n[ -z `"`$FAKE_REPORTGENERATOR_EXIT`" ] || exit `$FAKE_REPORTGENERATOR_EXIT`nexec '$Pwsh' -NoProfile -File `"`$0.ps1`""
    Set-Content -LiteralPath "$generator.ps1" -Value @'
$value = @{}
foreach ($a in Get-Content -LiteralPath (Join-Path $PSScriptRoot 'reportgenerator.args')) { $name, $v = $a.TrimStart('-') -split ':', 2; $value[$name] = $v }
$hits = @{}
foreach ($report in $value['reports'] -split ';') {
  foreach ($class in ([xml](Get-Content -LiteralPath $report -Raw)).SelectNodes('//class')) {
    foreach ($line in $class.lines.line) { $hits["$($class.filename):$($line.number)"] = [int]$hits["$($class.filename):$($line.number)"] + [int]$line.hits }
  }
}
New-Item -ItemType Directory -Force -Path $value['targetdir'] | Out-Null
$covered = @($hits.Values | Where-Object { $_ -gt 0 }).Count
Set-Content -LiteralPath (Join-Path $value['targetdir'] 'Summary.txt') -Value "Line coverage: $(100 * $covered / $hits.Count)%`nCovered lines: $covered`nCoverable lines: $($hits.Count)"
'@
    chmod +x $generator
    git -C $tree init --quiet --initial-branch fix/coverage
    git -C $tree -c user.name=t -c user.email=t@example.invalid -c commit.gpgsign=false commit --quiet --allow-empty -m init
    return $tree
  }

  function Invoke-Prepare([string]$Tree, [string[]]$Extra = @()) {
    $path = $env:PATH
    try {
      $env:PATH = "$(Join-Path $Tree 'bin')$([System.IO.Path]::PathSeparator)$path"
      $out = & $Pwsh -NoProfile -File (Join-Path $Tree 'scripts' 'Run-PR.ps1') -Action Prepare -NoHeader -SkipSonar -SkipFormat -SkipBuild `
        -SkipIntegration -CoverageThreshold 40 @Extra 2>&1 | Out-String
      $exit = $LASTEXITCODE
    } finally {
      $env:PATH = $path
    }
    $generatorArgs = Join-Path $Tree 'bin' 'reportgenerator.args'
    [pscustomobject]@{
      ExitCode = $exit
      Output   = $out -replace '\e\[[0-9;]*m', ''
      # The reports the step merged, from bin/Debug on.
      Merged   = @(if (Test-Path -LiteralPath $generatorArgs) {
          (Get-Content -LiteralPath $generatorArgs -TotalCount 1) -replace '^-reports:' -split ';' | ForEach-Object { $_.Substring($_.IndexOf('/bin/Debug/')) } | Sort-Object
        })
    }
  }
}

Describe 'Run-PR.ps1 reports the coverage of the run it made (#3333)' -Skip:$NoPosixShell {
  It 'counts this run''s net11.0 report and not a higher one an earlier run left under net10.0' {
    $tree = New-PrTree @{ AiUnit = 'New-Report $Tree net11.0 lib 5 ([datetime]::UtcNow)' }
    New-Report $tree 'net10.0' 'lib' 10 $Yesterday

    $r = Invoke-Prepare $tree '-SkipComponent'

    $r.Merged | Should -Be @('/bin/Debug/net11.0/TestResults/lib.cobertura.xml') -Because $r.Output
    $r.Output | Should -Match 'Coverage: 50% \(5 / 10 lines\)'
    $r.Output | Should -Match 'Left out 1 coverage report'
    $r.ExitCode | Should -Be 0
  }

  It 'counts every suite of the run, though each suite records a start of its own' {
    $tree = New-PrTree @{
      AiUnit      = 'New-Report $Tree net11.0 unit 5 ([datetime]::UtcNow)'
      # Its recorded start is an hour later than either report, so a step that went by the record would count neither.
      AiComponent = 'New-Report $Tree net11.0 component 7 ([datetime]::UtcNow); Write-CoverageRunStart -RepoRoot $Tree -StartedUtc ([datetime]::UtcNow.AddHours(1))'
    }

    $r = Invoke-Prepare $tree

    $r.Merged | Should -Be @('/bin/Debug/net11.0/TestResults/component.cobertura.xml', '/bin/Debug/net11.0/TestResults/unit.cobertura.xml') -Because $r.Output
    $r.Output | Should -Match 'Coverage: 60% \(12 / 20 lines\)'
    $r.ExitCode | Should -Be 0
  }

  It 'fails when the run left no report, <Case>' -ForEach @(
    @{ Case = 'though an earlier run did'; Leftover = $true }
    @{ Case = 'and no earlier run did either'; Leftover = $false }) {
    $tree = New-PrTree @{ AiUnit = '' }
    if ($Leftover) { New-Report $tree 'net10.0' 'lib' 10 $Yesterday }

    $r = Invoke-Prepare $tree '-SkipComponent'

    $r.ExitCode | Should -Be 1 -Because $r.Output
    $r.Output | Should -Match 'left no Cobertura report'
    $r.Output | Should -Not -Match 'Coverage: \d'
  }

  It 'stops at a failed coverage report under -FailFast, as at any other failed step' {
    $r = Invoke-Prepare (New-PrTree @{ AiUnit = '' }) '-SkipComponent', '-FailFast'

    $r.ExitCode | Should -Be 1
    $r.Output | Should -Match 'Coverage Report'
    $r.Output | Should -Not -Match 'Coverage Threshold'
  }

  It 'fails when reportgenerator <Case>, instead of reading the summary an earlier run left' -ForEach @(
    @{ Case = 'fails'; Exit = '3'; Says = 'reportgenerator exited with code 3' }
    @{ Case = 'writes no summary'; Exit = '0'; Says = 'reportgenerator reported no line coverage' }) {
    $tree = New-PrTree @{ AiUnit = 'New-Report $Tree net11.0 lib 5 ([datetime]::UtcNow)' }
    New-Item -ItemType Directory -Force -Path (Join-Path $tree 'coverage-report') | Out-Null
    Set-Content -LiteralPath (Join-Path $tree 'coverage-report' 'Summary.txt') -Value 'Line coverage: 99%'

    $env:FAKE_REPORTGENERATOR_EXIT = $Exit
    try { $r = Invoke-Prepare $tree '-SkipComponent' } finally { Remove-Item Env:FAKE_REPORTGENERATOR_EXIT }

    $r.ExitCode | Should -Be 1 -Because $r.Output
    $r.Output | Should -Match $Says
    $r.Output | Should -Not -Match '99%'
  }
}

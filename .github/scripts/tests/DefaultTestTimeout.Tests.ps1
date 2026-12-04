# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A test that waits forever used to hold its whole module (#2733): it never finished, the keyed [NotInParallel] tests
# queued behind it never started, and only the hang dump ended the module, with nothing in the TRX to name the test.
# Every test module now runs its tests under a default timeout (tests/DefaultTestTimeout.cs, compiled into every test
# project by Directory.Build.props), so such a hang is one named failing test and the rest of the module runs on.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:SharedFile = Join-Path $Root 'tests' 'DefaultTestTimeout.cs'
}

# The projects are found and read the way the build reads them: every tracked project file, evaluated by MSBuild (no
# build, no restore), so a test project is one whose evaluated WhizbangTestType names a test runner, and what it
# compiles is what MSBuild resolves, wherever the line that adds it lives. The dot folders (.github's coverage shapes,
# .claude) hold no product test projects.
Describe 'Every test project runs under the default test timeout (#2733)' {
  BeforeAll {
    $projects = @(& git -C $Root ls-files -- '*.csproj' | Where-Object { $_ -notmatch '(^|/)\.' })
    $script:Evaluated = @($projects | ForEach-Object -ThrottleLimit 8 -Parallel {
        $path = Join-Path $using:Root $_
        $output = & dotnet msbuild $path -nologo -getProperty:WhizbangTestType -getItem:Compile 2>&1
        $exit = $LASTEXITCODE
        $type = ''
        $compiled = @()
        if ($exit -eq 0) {
          $json = ($output -join "`n") | ConvertFrom-Json
          $type = [string]$json.Properties.WhizbangTestType
          $compiled = @($json.Items.Compile | ForEach-Object { [System.IO.Path]::GetFullPath($_.FullPath) })
        }
        [pscustomobject]@{ Project = $_; Exit = $exit; Output = ($output -join "`n"); Type = $type; Compiled = $compiled }
      })
    $script:TestProjects = @($Evaluated | Where-Object { $_.Type -and $_.Type -ne 'Benchmark' })
  }

  It 'evaluates every project' {
    $failed = @($Evaluated | Where-Object Exit -NE 0)
    $failed.Project | Should -BeNullOrEmpty -Because "a project MSBuild cannot evaluate is a project this check cannot see:`n$($failed.Output -join "`n")"
  }

  It 'finds the test projects under tests/ and samples/' {
    @($TestProjects | Where-Object Project -Like 'tests/*').Count | Should -BeGreaterThan 50 -Because 'with no test project found the check below would pass on nothing'
    @($TestProjects | Where-Object Project -Like 'samples/*').Count | Should -BeGreaterThan 5
  }

  It 'compiles tests/DefaultTestTimeout.cs into every test project' {
    $expected = [System.IO.Path]::GetFullPath($SharedFile)
    $missing = @($TestProjects | Where-Object { $_.Compiled -notcontains $expected })
    $missing.Project | Should -BeNullOrEmpty -Because 'a test project without it runs a test that never completes until the hang dump ends the module'
  }
}

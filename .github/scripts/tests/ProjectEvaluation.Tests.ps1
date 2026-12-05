# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# scripts/lib/ProjectEvaluation.psm1 reads what `dotnet msbuild -getProperty -getItem` printed for one project, for the
# checks that read every project the way the build does (DefaultTestTimeout.Tests.ps1). The JSON is on standard output;
# anything MSBuild writes to standard error, or prints before the JSON, is not part of it (#2733: the CI job's
# evaluation printed a line starting with "M" beside the JSON, and parsing the two together failed with a JSON error
# that named no project). A project MSBuild cannot evaluate fails with a message naming it.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  Import-Module (Join-Path $Root 'scripts' 'lib' 'ProjectEvaluation.psm1') -Force

  $script:Json = @'
{
  "Properties": {
    "WhizbangTestType": "Unit"
  },
  "Items": {
    "Compile": [
      { "Identity": "/r/tests/Shared.cs", "FullPath": "/r/tests/Shared.cs" },
      { "Identity": "Program.cs", "FullPath": "/r/tests/A.Tests/Program.cs" }
    ]
  }
}
'@

  # What `& dotnet ... 2>&1` hands back: standard output as strings, standard error as ErrorRecords.
  function New-StandardError([string]$Text) {
    [System.Management.Automation.ErrorRecord]::new([System.Exception]::new($Text), 'NativeCommandError', 'NotSpecified', $null)
  }
}

Describe 'ConvertFrom-ProjectEvaluation' {
  It 'reads the test type and the full path of every compiled file' {
    $evaluation = ConvertFrom-ProjectEvaluation -Project 'tests/A.Tests/A.Tests.csproj' -ExitCode 0 -Output ($Json -split "`n")

    $evaluation.Project | Should -Be 'tests/A.Tests/A.Tests.csproj'
    $evaluation.Type | Should -Be 'Unit'
    $evaluation.Compiled | Should -Be @([System.IO.Path]::GetFullPath('/r/tests/Shared.cs'), [System.IO.Path]::GetFullPath('/r/tests/A.Tests/Program.cs'))
  }

  It 'leaves out what MSBuild wrote to standard error' {
    $output = @(New-StandardError 'MSBuild version 18.0 for .NET') + ($Json -split "`n") + @(New-StandardError 'MSB4011: imported twice')

    (ConvertFrom-ProjectEvaluation -Project 'p.csproj' -ExitCode 0 -Output $output).Type | Should -Be 'Unit'
  }

  It 'skips text printed on standard output before the JSON' {
    $output = @('MSBuild version 18.0 for .NET', 'Welcome to .NET!') + ($Json -split "`n")

    (ConvertFrom-ProjectEvaluation -Project 'p.csproj' -ExitCode 0 -Output $output).Type | Should -Be 'Unit'
  }

  It 'reads a project that sets no test type and compiles nothing' {
    $evaluation = ConvertFrom-ProjectEvaluation -Project 'src/L/L.csproj' -ExitCode 0 -Output @('{ "Properties": { "WhizbangTestType": "" }, "Items": {} }')

    $evaluation.Type | Should -Be ''
    @($evaluation.Compiled).Count | Should -Be 0
  }

  It 'fails naming the project, with what MSBuild said, when the evaluation fails' {
    $output = @(New-StandardError 'error MSB4236: The SDK could not be found.')

    { ConvertFrom-ProjectEvaluation -Project 'samples/X/X.csproj' -ExitCode 1 -Output $output } |
      Should -Throw '*samples/X/X.csproj*exit 1*MSB4236*'
  }

  It 'fails naming the project when MSBuild printed no evaluation' {
    { ConvertFrom-ProjectEvaluation -Project 'samples/X/X.csproj' -ExitCode 0 -Output @('MSBuild version 18.0') } |
      Should -Throw '*samples/X/X.csproj*no evaluation*MSBuild version 18.0*'
  }

  It 'fails naming the project when the evaluation is not JSON' {
    { ConvertFrom-ProjectEvaluation -Project 'samples/X/X.csproj' -ExitCode 0 -Output @('{ not json') } |
      Should -Throw '*samples/X/X.csproj*not JSON*'
  }
}

# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# What the ILRepack merges write cannot fill a pipe nobody reads (#3450).
#
# ILRepack writes straight to the process's standard output. In a child MSBuild process that is a pipe the parent build
# does not read, which holds 64 KB on Linux: once the merges of one process had written that much, the next write
# blocked and the build waited forever. Each merge wrote about 9,500 bytes, nearly all of it two warnings repeated for
# the System.Index and System.Range polyfills that both merged assemblies carry.
#
# So every merge treats the types of namespace System both assemblies have as one type, which leaves nothing to warn
# about, and logs what it wrote to a file. Directory.Build.targets fails the build when one merge wrote more than
# WhizbangMergeOutputLimit, and that limit times the number of merges in a build stays below what the pipe holds.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:PipeBytes = 65536
  $script:Targets = @(Get-ChildItem -Path (Join-Path $Root 'src') -Filter 'ILRepack.targets' -Recurse -File)
  $script:AProject = Join-Path $Root 'src' 'Whizbang.Sagas.Generators' 'Whizbang.Sagas.Generators.csproj'

  # Runs the check on a merge that logged $Characters characters, in a folder of its own. The merged assembly there is a file to delete.
  function script:Invoke-MergeCheck([int]$Characters) {
    $folder = Join-Path ([System.IO.Path]::GetTempPath()) "merge-output-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $folder | Out-Null
    try {
      $assembly = Join-Path $folder 'Whizbang.Sagas.Generators.dll'
      Set-Content -LiteralPath $assembly -Value 'merged'
      Set-Content -NoNewline -LiteralPath (Join-Path $folder 'merge.log') -Value ('x' * $Characters)
      $output = dotnet msbuild $AProject -nologo -t:WhizbangCheckMergeOutput "-p:IntermediateOutputPath=$folder/" "-p:WhizbangMergeLog=$folder/merge.log" 2>&1
      [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output -join "`n"); AssemblyKept = Test-Path -LiteralPath $assembly }
    }
    finally { Remove-Item -Recurse -Force -LiteralPath $folder }
  }

  $script:Limit = [int](dotnet msbuild $AProject -nologo -getProperty:WhizbangMergeOutputLimit)
}

Describe 'The output of every ILRepack merge' {
  It 'finds the merges, so the rules below are not vacuous' {
    $Targets.Count | Should -BeGreaterOrEqual 6
  }

  It 'merges the System polyfills both assemblies carry, logs what it writes, and is checked before it counts as done' {
    foreach ($file in $Targets) {
      $xml = [xml](Get-Content -Raw -LiteralPath $file.FullName)
      $merge = @($xml.SelectNodes('//*[local-name()="ILRepack"]'))[0]
      $merge.GetAttribute('AllowedDuplicateNamespaces') | Should -Be 'System' -Because "$($file.FullName) warns for every use of a duplicated System.Index otherwise"
      $merge.GetAttribute('LogFile') | Should -Be '$(WhizbangMergeLog)' -Because "the check reads what $($file.FullName) wrote"
      $merge.GetAttribute('ContinueOnError') | Should -BeNullOrEmpty -Because 'a failed merge fails the build'
      $tasks = @($merge.ParentNode.ChildNodes | Where-Object NodeType -eq 'Element' | ForEach-Object LocalName)
      $check = $merge.NextSibling
      while ($check.NodeType -ne 'Element') { $check = $check.NextSibling }
      $check.LocalName | Should -Be 'CallTarget' -Because "$($file.FullName) checks the merge right after it"
      $check.GetAttribute('Targets') | Should -Be 'WhizbangCheckMergeOutput'
      $tasks.IndexOf('Touch') | Should -BeGreaterThan $tasks.IndexOf('CallTarget') -Because 'the stamp says the merge is done'
    }
  }

  It 'is logged to an absolute path, which a build on threads (-mt) needs: they share one current directory' {
    foreach ($project in $AProject, ($AProject -replace '\.csproj$', '.RoslynBaseline.csproj')) {
      $log = [string](dotnet msbuild $project -nologo -getProperty:WhizbangMergeLog)
      [System.IO.Path]::IsPathFullyQualified($log.Trim()) | Should -BeTrue -Because $log
    }
  }

  It 'cannot fill the pipe, even when one process runs every merge of a build' {
    $merges = @($Targets | ForEach-Object { Get-ChildItem -LiteralPath $_.DirectoryName -Filter '*.csproj' -File }).Count
    $merges | Should -BeGreaterOrEqual $Targets.Count
    $Limit | Should -BeGreaterThan 0
    ($merges * $Limit) | Should -BeLessThan $PipeBytes -Because "$merges merges may each write $Limit bytes; lower WhizbangMergeOutputLimit"
  }
}

Describe 'WhizbangCheckMergeOutput' {
  It 'accepts a merge that wrote no more than the limit' {
    $result = Invoke-MergeCheck $Limit
    $result.ExitCode | Should -Be 0 -Because $result.Output
    $result.AssemblyKept | Should -BeTrue
  }

  It 'fails a merge that wrote more, and has the next build compile and merge again' {
    $result = Invoke-MergeCheck ($Limit + 1)
    $result.ExitCode | Should -Not -Be 0
    $result.Output | Should -Match "error.*ILRepack wrote $($Limit + 1) characters.*more than $Limit.*#3450"
    $result.AssemblyKept | Should -BeFalse -Because 'a merged assembly left behind would be merged into itself'
  }
}

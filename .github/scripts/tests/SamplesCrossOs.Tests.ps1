# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The samples workflow (samples-cross-os.yml, #3119) builds the samples on Windows and macOS only: ci.yml builds the
# same samples on Linux through Whizbang.slnx, so a sample this workflow builds that is missing from the solution
# would have no Linux build at all. And its macOS leg runs on a pull request only when the change can break a macOS
# build of the samples (.github/samples-macos-paths.txt), on every push to develop, and on a dispatch.
#
# Owner: the header and the legs job of .github/workflows/samples-cross-os.yml.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:WorkflowPath = Join-Path $Root '.github' 'workflows' 'samples-cross-os.yml'
  $script:Workflow = Get-Content -Raw -LiteralPath $WorkflowPath
  $script:MacPathsFile = Join-Path $Root '.github' 'samples-macos-paths.txt'

  # The solution's projects, as repository-relative paths with forward slashes.
  $script:SolutionProjects = @(([xml](Get-Content -Raw -LiteralPath (Join-Path $Root 'Whizbang.slnx'))).SelectNodes('//Project') |
      ForEach-Object { ([string]$_.Path).Replace('\', '/') })

  # The targets the build step restores and builds: every quoted samples/... .sln or .csproj in the workflow.
  $script:Targets = @([regex]::Matches($Workflow, "'(samples/[^']+\.(?:sln|csproj))'") | ForEach-Object { $_.Groups[1].Value })

  # A target's projects: itself for a project, and every project a .sln lists for a solution.
  function script:Get-TargetProject([string]$Target) {
    if ($Target -like '*.csproj') { return $Target }
    $directory = [System.IO.Path]::GetDirectoryName($Target).Replace('\', '/')
    [regex]::Matches((Get-Content -Raw -LiteralPath (Join-Path $Root $Target)), '"([^"]+\.csproj)"') |
      ForEach-Object { "$directory/$($_.Groups[1].Value.Replace('\', '/'))" }
  }

  # The non-comment lines of a path list.
  function script:Get-PathList([string]$Path) {
    @(Get-Content -LiteralPath $Path | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
  }

  # The paths a trigger of the workflow lists (pull_request or push).
  function script:Get-TriggerPath([string]$Trigger) {
    $block = [regex]::Match($Workflow, "(?ms)^  ${Trigger}:\s*\n(.*?)(?=^  \S)").Groups[1].Value
    @([regex]::Matches($block, "(?m)^      - '([^']+)'") | ForEach-Object { $_.Groups[1].Value })
  }
}

Describe 'The samples the workflow builds' {
  It 'lists the targets it builds' {
    $Targets.Count | Should -BeGreaterThan 0
  }

  It 'builds <_>, which exists' -ForEach @(
    [regex]::Matches((Get-Content -Raw (Join-Path $PSScriptRoot '..' '..' 'workflows' 'samples-cross-os.yml')), "'(samples/[^']+\.(?:sln|csproj))'") |
      ForEach-Object { $_.Groups[1].Value }
  ) {
    Join-Path $Root $_ | Should -Exist
  }

  It 'has every project of every target in Whizbang.slnx, which ci.yml builds on Linux' {
    $projects = @($Targets | ForEach-Object { Get-TargetProject $_ })
    $projects.Count | Should -BeGreaterThan $Targets.Count
    $missing = @($projects | Where-Object { $SolutionProjects -notcontains $_ })
    $missing | Should -BeNullOrEmpty -Because 'a sample outside the solution has no Linux build, and this workflow has no Linux leg'
  }

  It 'says in its header that Linux is left out because ci.yml builds the samples through Whizbang.slnx' {
    $header = ($Workflow -split "`n" | Where-Object { $_ -match '^#' }) -join "`n"
    $header | Should -Match 'Linux'
    $header | Should -Match 'Whizbang\.slnx'
    $header | Should -Match 'SamplesCrossOs\.Tests\.ps1'
  }
}

Describe 'The macOS leg' {
  It 'is chosen on a pull request by the diff against .github/samples-macos-paths.txt, failing toward running it' {
    $Workflow | Should -Match '(?m)^  legs:\s*$'
    $Workflow | Should -Match 'Test-DiffTouchesPathList\.ps1 -Base "\$BASE" -Head "\$HEAD" -List \.github/samples-macos-paths\.txt'
    # Only a pull request can leave macOS out; a push to develop and a dispatch always build on both.
    $Workflow | Should -Match '(?m)if \[ "\$EVENT" != pull_request \]'
    $Workflow | Should -Match 'needs: legs'
    $Workflow | Should -Match 'matrix: \$\{\{ fromJSON\(needs\.legs\.outputs\.matrix\) \}\}'
  }

  It 'keeps Windows on every run the workflow starts' {
    $Workflow | Should -Match '"os":"windows-latest","name":"Windows"'
  }

  It 'lists only paths the pull_request trigger also lists, so a listed change starts the workflow' {
    $macOs = Get-PathList $MacPathsFile
    $macOs | Should -Contain 'samples/**'
    $prPaths = Get-TriggerPath 'pull_request'
    $prPaths | Should -Contain 'src/**'
    @($macOs | Where-Object { $prPaths -notcontains $_ }) | Should -BeNullOrEmpty
  }

  It 'is not started by a library-only or Windows-only change on a pull request' {
    $macOs = Get-PathList $MacPathsFile
    $macOs | Should -Not -Contain 'src/**'
    $macOs | Should -Not -Contain '.github/scripts/Install-DotNetSdkWindows.ps1'
  }

  It 'lists the same paths on push as on pull_request, so develop builds macOS for every change a pull request could skip' {
    Get-TriggerPath 'push' | Should -Be (Get-TriggerPath 'pull_request')
  }
}

# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Which test projects Run-Tests.ps1 -ProjectFilter and -ExcludeProjectFilter select (#2974).

.DESCRIPTION
    Both are regular expressions matched against the project NAME: the file name without its .csproj or .dll
    extension, such as Whizbang.Data.EFCore.Postgres.Tests. Never its path. Every step of a run uses this one rule:
    the up-front check, the build, -CountTests, -Coverage and the discovery of the test DLLs. The script used to match
    the .csproj path at some steps and the DLL file name at others, so a path-shaped pattern built the solution and
    then ran nothing, or excluded a project at one step and ran it at the next.

    A filter that selects no project is refused before anything builds, naming the pattern.
#>

<#
.SYNOPSIS
    The project name for a .csproj or test DLL path: its file name without the extension.
#>
function Get-TestProjectName {
  [CmdletBinding()]
  [OutputType([string])]
  param([Parameter(Mandatory)] [string]$Path)
  # Either separator, whichever platform wrote the path.
  [System.IO.Path]::GetFileNameWithoutExtension(($Path -split '[/\\]')[-1])
}

<#
.SYNOPSIS
    Whether the project behind Path (a .csproj or a test DLL) is selected: its name matches ProjectFilter (or there is
    none) and does not match ExcludeProjectFilter (or there is none).
#>
function Test-TestProjectSelected {
  [CmdletBinding()]
  [OutputType([bool])]
  param(
    [Parameter(Mandatory)] [string]$Path,
    [string]$ProjectFilter = '',
    [string]$ExcludeProjectFilter = ''
  )
  $name = Get-TestProjectName -Path $Path
  (-not $ProjectFilter -or $name -match $ProjectFilter) -and (-not $ExcludeProjectFilter -or $name -notmatch $ExcludeProjectFilter)
}

<#
.SYNOPSIS
    Every project under tests/ and samples/ in RepoRoot, outside build output: the projects a filter is checked
    against before the run builds anything.
#>
function Get-DeclaredTestProjectPath {
  [CmdletBinding()]
  [OutputType([string[]])]
  param([Parameter(Mandatory)] [string]$RepoRoot)
  foreach ($folder in 'tests', 'samples') {
    Get-ChildItem -Path (Join-Path $RepoRoot $folder) -Recurse -Filter '*.csproj' -File -ErrorAction SilentlyContinue |
      Where-Object { $_.FullName -notmatch '[/\\](bin|obj)[/\\]' } |
      ForEach-Object { $_.FullName }
  }
}

# The sentence telling a caller whose pattern matched paths that names are matched; empty when it matched no path.
function Get-PathHint([string]$Pattern, [string[]]$ProjectPath) {
  $byPath = @($ProjectPath | Where-Object { $_ -match $Pattern })
  if ($byPath.Count -eq 0) { return '' }
  $names = ($byPath | ForEach-Object { Get-TestProjectName -Path $_ }) -join ', '
  " It matches the path of $($byPath.Count) project(s) ($names); match the name instead, such as '^$([regex]::Escape((Get-TestProjectName -Path $byPath[0])))$'."
}

<#
.SYNOPSIS
    Why ProjectFilter and ExcludeProjectFilter cannot run against the projects in ProjectPath, or $null when they can.

.DESCRIPTION
    Refuses a pattern that is not a regular expression, an include that selects no project, an exclude that excludes
    none (an "everything except X" run whose pattern misses X would otherwise run X), and an include and exclude that
    together leave none. A pattern that matches a project's path but not its name says so.
#>
function Get-ProjectFilterError {
  [CmdletBinding()]
  [OutputType([string])]
  param(
    [AllowEmptyCollection()] [string[]]$ProjectPath = @(),
    [string]$ProjectFilter = '',
    [string]$ExcludeProjectFilter = ''
  )
  if (-not $ProjectFilter -and -not $ExcludeProjectFilter) { return $null }
  $rule = 'It is a regular expression matched against the project name (such as Whizbang.Core.Tests), not its path.'
  foreach ($p in @(@{ Name = '-ProjectFilter'; Pattern = $ProjectFilter }, @{ Name = '-ExcludeProjectFilter'; Pattern = $ExcludeProjectFilter })) {
    if (-not $p.Pattern) { continue }
    try {
      $null = [regex]::new($p.Pattern)
    } catch {
      return "$($p.Name) '$($p.Pattern)' is not a valid regular expression: $($_.Exception.InnerException.Message)"
    }
  }

  $names = @($ProjectPath | ForEach-Object { Get-TestProjectName -Path $_ })
  if ($ProjectFilter -and @($names | Where-Object { $_ -match $ProjectFilter }).Count -eq 0) {
    return "-ProjectFilter '$ProjectFilter' selects no test project. $rule$(Get-PathHint $ProjectFilter $ProjectPath)"
  }
  if ($ExcludeProjectFilter -and @($names | Where-Object { $_ -match $ExcludeProjectFilter }).Count -eq 0) {
    return "-ExcludeProjectFilter '$ExcludeProjectFilter' excludes no test project, so it would run every project it was meant to leave out. $rule$(Get-PathHint $ExcludeProjectFilter $ProjectPath)"
  }
  if (@($ProjectPath | Where-Object { Test-TestProjectSelected -Path $_ -ProjectFilter $ProjectFilter -ExcludeProjectFilter $ExcludeProjectFilter }).Count -eq 0) {
    return "-ProjectFilter '$ProjectFilter' and -ExcludeProjectFilter '$ExcludeProjectFilter' together leave no test project. $rule"
  }
  return $null
}

Export-ModuleMember -Function Get-TestProjectName, Test-TestProjectSelected, Get-DeclaredTestProjectPath, Get-ProjectFilterError

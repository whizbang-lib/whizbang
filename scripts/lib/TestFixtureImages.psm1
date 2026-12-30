# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    The container images the test projects of a run start, pulled before any test's clock runs (#3309).

.DESCRIPTION
    The first test that needs a container used to pull its image inside the start it waits on, so a slow registry spent
    the start's deadline. Run-Tests.ps1 pulls the images of the projects it is about to run first, where no timeout is
    running, and the start then finds them local.

    The images are read from the source, so the list cannot drift from what the fixtures start:

    - A constant of an *Images class in src/Whizbang.Testing/Containers (CiImages, AzuriteImages,
      ServiceBusEmulatorImages) that the project's code names.
    - The images of a fixture in that folder that the project's code names (SharedPostgresContainer starts
      CiImages.PGVECTOR), which are the constants the fixture's own file names.
    - A digest-pinned image constant the project declares itself.

    A project's code is every .cs file under it, and every file its .csproj links in. A project whose tests give a
    fixture a Docker of their own names it in <WhizbangStandInFixtures> (names separated by ;), and its images are left out.
    .github/scripts/tests/TestFixtureImages.Tests.ps1 fails on an image written into a container builder as a literal,
    which this list would miss.
#>

Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'CiImages.psm1')

$script:ImageConstant = '\bconst\s+string\s+(?<name>\w+)\s*=\s*"(?<image>[a-z0-9][a-z0-9._/-]*(?::[A-Za-z0-9_][A-Za-z0-9_.-]*(?:@sha256:[a-f0-9]{64})?|@sha256:[a-f0-9]{64}))"\s*;'

function Get-ContainerSource {
  # Name (the type each file declares) and Text of every file in Whizbang.Testing's Containers folder.
  param([string]$RepoRoot)
  $folder = Join-Path $RepoRoot 'src' 'Whizbang.Testing' 'Containers'
  foreach ($file in Get-ChildItem -LiteralPath $folder -Filter '*.cs' -File -ErrorAction SilentlyContinue) {
    [pscustomobject]@{ Name = $file.BaseName; Text = Get-Content -Raw -LiteralPath $file.FullName }
  }
}

function Get-ProjectSource {
  # The text of every file a test project compiles from the repository: its own .cs files and those it links in.
  param([string]$ProjectPath)
  $folder = Split-Path -Parent $ProjectPath
  $files = @(Get-ChildItem -LiteralPath $folder -Filter '*.cs' -File -Recurse |
      Where-Object { [System.IO.Path]::GetRelativePath($folder, $_.FullName) -notmatch '^(bin|obj)[/\\]' } |
      ForEach-Object FullName)
  $links = [regex]::Matches((Get-Content -Raw -LiteralPath $ProjectPath), '<Compile\s+Include="(?<path>[^"*$]+\.cs)"') |
    ForEach-Object { Join-Path $folder $_.Groups['path'].Value } |
    Where-Object { Test-Path -LiteralPath $_ }
  (@($files) + @($links) | ForEach-Object { Get-Content -Raw -LiteralPath $_ }) -join "`n"
}

<#
.SYNOPSIS
    The images the fixtures of the test projects in ProjectPath (.csproj paths) start, by the names the code uses,
    sorted, each once.
#>
function Get-TestFixtureImage {
  [CmdletBinding()]
  [OutputType([string[]])]
  param(
    [Parameter(Mandatory)] [string]$RepoRoot,
    [Parameter(Mandatory)] [AllowEmptyCollection()] [string[]]$ProjectPath
  )
  $sources = @(Get-ContainerSource -RepoRoot $RepoRoot)
  # What naming each of these in a project's code starts: "CiImages.PGVECTOR", "SharedPostgresContainer".
  $starts = @{}
  foreach ($source in $sources | Where-Object Name -Like '*Images') {
    foreach ($constant in [regex]::Matches($source.Text, $script:ImageConstant)) {
      $starts["$($source.Name).$($constant.Groups['name'].Value)"] = @($constant.Groups['image'].Value)
    }
  }
  $constants = @($starts.Keys)
  foreach ($source in $sources | Where-Object Name -NotLike '*Images') {
    $named = @($constants | Where-Object { $source.Text -match "\b$([regex]::Escape($_))\b" } | ForEach-Object { $starts[$_] })
    if ($named.Count -gt 0) { $starts[$source.Name] = $named }
  }

  $images = foreach ($project in $ProjectPath) {
    $text = Get-ProjectSource -ProjectPath $project
    $standIns = [regex]::Match((Get-Content -Raw -LiteralPath $project), '<WhizbangStandInFixtures>([^<]+)</WhizbangStandInFixtures>').Groups[1].Value -split ';'
    foreach ($name in $starts.Keys | Where-Object { $_ -notin $standIns }) {
      if ($text -match "\b$([regex]::Escape($name))\b") { $starts[$name] }
    }
    [regex]::Matches($text, $script:ImageConstant) | ForEach-Object { $_.Groups['image'].Value } | Where-Object { $_ -like '*@sha256:*' }
  }
  return @($images | Sort-Object -Unique)
}

<#
.SYNOPSIS
    Pulls each image that is not local yet, from where the fixtures pull it (the CI mirror or its own registry).
.DESCRIPTION
    A pull that fails is a warning, not a failure: the start that needs the image pulls it again within its own deadline
    and fails naming it, and a project may name an image that no test of this run starts.
#>
function Install-TestFixtureImage {
  [CmdletBinding()]
  param([Parameter(Mandatory)] [AllowEmptyCollection()] [string[]]$Image)
  if ($Image.Count -eq 0 -or -not (Test-DockerAvailable)) { return }
  foreach ($name in $Image) {
    $source = Resolve-CiImage -Image $name
    docker image inspect $source 2>&1 | Out-Null
    if ($LASTEXITCODE -eq 0) { continue }
    Write-Host "Pulling $source before the tests start..." -ForegroundColor Gray
    $output = docker pull --quiet $source 2>&1
    if ($LASTEXITCODE -ne 0) {
      Write-Warning "Could not pull $source, so the first test that needs it pulls it: $($output -join ' ')"
    }
  }
}

Export-ModuleMember -Function Get-TestFixtureImage, Install-TestFixtureImage

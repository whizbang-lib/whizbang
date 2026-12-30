# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The images a run's test projects start are pulled before any test's clock runs (#3309): a test that waited on a shared
# container's first start could time out during the image pull. The list is read from the source, so these tests hold what
# is read from the real projects, and refuse the one shape the reading would miss. Docker is mocked.

BeforeAll {
  if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    Set-Item -Path 'function:global:docker' -Value ([scriptblock]::Create("throw 'docker is not installed'"))
  }
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  Import-Module (Join-Path $Root 'scripts' 'lib' 'TestFixtureImages.psm1') -Force

  function Get-ProjectImage([string]$Name) {
    $project = @(& git -C $Root ls-files -- "*/$Name.csproj")
    $project | Should -HaveCount 1
    @(Get-TestFixtureImage -RepoRoot $Root -ProjectPath (Join-Path $Root $project[0]))
  }
}

Describe 'Get-TestFixtureImage reads what the fixtures start' {
  It '<Project> starts <Image>' -ForEach @(
    @{ Project = 'Whizbang.Storage.AzureBlob.Integration.Tests'; Image = @('mcr.microsoft.com/azure-storage/azurite:*') }
    # It links the Azurite fixture in from the project above.
    @{ Project = 'Whizbang.Archive.AzureBlob.Integration.Tests'; Image = @('mcr.microsoft.com/azure-storage/azurite:*') }
    @{ Project = 'Whizbang.Central.Integration.Tests'; Image = @('nagyesta/lowkey-vault:*') }
    @{ Project = 'Whizbang.Data.EFCore.Postgres.Tests'; Image = @('pgvector/pgvector:pg17', 'edoburu/pgbouncer:v1.25*', 'edoburu/pgbouncer:v1.26*') }
    @{ Project = 'Whizbang.Transports.RabbitMQ.Integration.Tests'; Image = @('rabbitmq:*') }
    @{ Project = 'Whizbang.Transports.AzureServiceBus.Integration.Tests'; Image = @('mcr.microsoft.com/azure-messaging/servicebus-emulator:*', 'mcr.microsoft.com/mssql/azure-sql-db-server@sha256:*') }
    @{ Project = 'ECommerce.AzureServiceBus.Integration.Tests'; Image = @('mcr.microsoft.com/azure-messaging/servicebus-emulator:*', 'mcr.microsoft.com/mssql/azure-sql-db-server@sha256:*') }
  ) {
    $images = Get-ProjectImage $Project
    foreach ($expected in $Image) {
      @($images | Where-Object { $_ -like $expected }) | Should -HaveCount 1 -Because "$Project starts $expected (read: $($images -join ', '))"
    }
  }

  It 'gives a project that starts no container none, and names an image shared by two projects once' {
    Get-ProjectImage 'Whizbang.Partitioning.Tests' | Should -BeNullOrEmpty
    $projects = 'Whizbang.Storage.AzureBlob.Integration.Tests', 'Whizbang.Archive.AzureBlob.Integration.Tests' |
      ForEach-Object { Join-Path $Root 'tests' $_ "$_.csproj" }
    @(Get-TestFixtureImage -RepoRoot $Root -ProjectPath $projects | Where-Object { $_ -like '*azurite*' }) | Should -HaveCount 1
  }

  It 'leaves out a fixture whose tests run on a stand-in, as the project declares' {
    # Its tests of ServiceBusEmulatorHost give it a Docker of their own, so 3 GB of images would be pulled for nothing.
    Get-ProjectImage 'Whizbang.Testing.Integration.Tests' | Should -Be 'pgvector/pgvector:pg17'
  }

  It 'answers nothing for no project, and in a repository without the container fixtures' {
    @(Get-TestFixtureImage -RepoRoot $Root -ProjectPath @()) | Should -BeNullOrEmpty
    $project = Join-Path $TestDrive 'Bare.Tests.csproj'
    Set-Content -LiteralPath $project -Value '<Project />'
    @(Get-TestFixtureImage -RepoRoot $TestDrive -ProjectPath $project) | Should -BeNullOrEmpty
  }

  It 'finds no image written into a container builder as a literal, which the list above would miss' {
    # The analyzer tests hold such builders as source text for the analyzer to reject.
    $literal = @(& git -C $Root grep -nE 'new [A-Za-z]+Builder\("[a-z0-9./_-]+[:@]' -- 'tests/*.cs' 'samples/*.cs' ':!tests/Whizbang.TestAnalyzers.Tests/*')
    $literal | Should -BeNullOrEmpty -Because 'an image is a constant of an *Images class in src/Whizbang.Testing/Containers, or a digest-pinned constant'
  }
}

Describe 'Install-TestFixtureImage' {
  BeforeEach {
    $script:Calls = [System.Collections.Generic.List[string]]::new()
    Mock Test-DockerAvailable -ModuleName TestFixtureImages { $true }
    Mock docker -ModuleName TestFixtureImages {
      $line = $args -join ' '
      $script:Calls.Add($line)
      $global:LASTEXITCODE = if ($line -match '^image inspect .*(missing|broken)' -or $line -match '^pull .*broken') { 1 } else { 0 }
    }
  }

  It 'pulls only the images that are not local' {
    Install-TestFixtureImage -Image 'registry.example/local:1', 'registry.example/missing:1'
    @($Calls | Where-Object { $_ -like 'pull*' }) | Should -Be 'pull --quiet registry.example/missing:1'
  }

  It 'pulls a Docker Hub image from the CI mirror when one is set, as the fixtures do' {
    $saved = $env:TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX
    try {
      $env:TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX = 'mirror.example/ci/'
      Install-TestFixtureImage -Image 'vendor/missing:1'
    } finally {
      $env:TESTCONTAINERS_HUB_IMAGE_NAME_PREFIX = $saved
    }
    $Calls | Should -Contain 'pull --quiet mirror.example/ci/vendor/missing:1'
  }

  It 'warns about an image it cannot pull and goes on to the next' {
    $warnings = Install-TestFixtureImage -Image 'registry.example/broken:1', 'registry.example/missing:1' 3>&1 | Out-String
    $warnings | Should -Match 'registry\.example/broken:1'
    $Calls | Should -Contain 'pull --quiet registry.example/missing:1'
  }

  It 'calls no docker for no image, or where there is none' {
    Install-TestFixtureImage -Image @()
    Mock Test-DockerAvailable -ModuleName TestFixtureImages { $false }
    Install-TestFixtureImage -Image 'registry.example/missing:1'
    $Calls | Should -BeNullOrEmpty
  }
}

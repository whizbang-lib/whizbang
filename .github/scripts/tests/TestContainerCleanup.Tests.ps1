# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Which test containers a Run-Tests.ps1 run removes (#2952). Several runs share one Docker on a build server, and
# the shared containers (whizbang-test-postgres, -rabbitmq) and the Service Bus emulator pairs
# (whizbang-test-servicebus-<suite>-<slot>, whizbang-test-mssql-<suite>-<slot>) are reused from run to run, so no run owns them.
# Testcontainers' reapers (testcontainers/ryuk) belong to one test process each and remove themselves when it
# ends. A run therefore removes nothing by default; the full cleanup (-CleanupOnly, -FullCleanup) removes every
# Whizbang test container and reaper and prunes networks and volumes, only when asked. Docker is mocked: these
# tests never touch a real container.

BeforeAll {
  # Pester mocks only a command that exists, and a runner may lack Docker. A stand-in lets the mocks attach; it
  # throws if a test ever reaches it unmocked.
  if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    Set-Item -Path 'function:global:docker' -Value ([scriptblock]::Create("throw 'docker is not installed'"))
  }
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  Import-Module (Join-Path $Root 'scripts' 'lib' 'TestContainerCleanup.psm1') -Force

  # The docker calls the cleanup made, each as one string ("stop id-pg", "volume prune -f").
  function Get-DockerCall {
    $script:DockerCalls | ForEach-Object { $_ -join ' ' }
  }
}

Describe 'Invoke-FullTestContainerCleanup' {
  BeforeEach {
    $script:DockerCalls = [System.Collections.Generic.List[object]]::new()
    Mock Test-DockerAvailable -ModuleName TestContainerCleanup { $true }
  }

  Context 'with the shared containers, another run''s emulator pair and two reapers on the machine' {
    BeforeEach {
      Mock docker -ModuleName TestContainerCleanup {
        $script:DockerCalls.Add(@($args))
        $line = $args -join ' '
        if ($line -match '^ps .*name=whizbang-test-') { 'id-pg', 'id-rabbit', 'id-sb', 'id-mssql' }
        elseif ($line -match '^ps .*ancestor=testcontainers/ryuk') { 'id-ryuk-1', 'id-ryuk-2' }
      }
      Invoke-FullTestContainerCleanup
    }

    It 'stops and removes <Id>' -ForEach @(
      @{ Id = 'id-pg' }, @{ Id = 'id-rabbit' }, @{ Id = 'id-sb' }, @{ Id = 'id-mssql' }, @{ Id = 'id-ryuk-1' }, @{ Id = 'id-ryuk-2' }
    ) {
      Get-DockerCall | Should -Contain "stop $Id"
      Get-DockerCall | Should -Contain "rm $Id"
    }

    It 'prunes networks and volumes' {
      Get-DockerCall | Should -Contain 'network prune -f'
      Get-DockerCall | Should -Contain 'volume prune -f'
    }

    It 'lists only Whizbang test containers and Testcontainers reapers, never every container' {
      @(Get-DockerCall | Where-Object { $_ -like 'ps *' }) | Should -Be @(
        'ps -a --filter name=whizbang-test- --format {{.ID}}',
        'ps -a --filter ancestor=testcontainers/ryuk --format {{.ID}}'
      )
    }
  }

  Context 'where there is no docker at all' {
    It 'calls no docker command' {
      Mock Test-DockerAvailable -ModuleName TestContainerCleanup { $false }
      Mock docker -ModuleName TestContainerCleanup { $script:DockerCalls.Add(@($args)) }
      Invoke-FullTestContainerCleanup
      $script:DockerCalls | Should -BeNullOrEmpty
    }
  }

  Context 'with no test containers on the machine' {
    It 'removes nothing and still prunes' {
      Mock docker -ModuleName TestContainerCleanup { $script:DockerCalls.Add(@($args)) }
      Invoke-FullTestContainerCleanup
      Get-DockerCall | Where-Object { $_ -like 'stop *' -or $_ -like 'rm *' } | Should -BeNullOrEmpty
      Get-DockerCall | Should -Contain 'network prune -f'
      Get-DockerCall | Should -Contain 'volume prune -f'
    }
  }
}

Describe 'Get-CleanupParameterWarning' {
  It 'warns that -Cleanup no longer removes containers when it is passed as $true' {
    Get-CleanupParameterWarning -Bound $true -Value $true | Should -Match '-FullCleanup'
  }

  It 'says nothing for <Case>' -ForEach @(
    @{ Case = 'the default (not passed)'; Bound = $false; Value = $true }
    @{ Case = '-Cleanup:$false'; Bound = $true; Value = $false }
  ) {
    Get-CleanupParameterWarning -Bound $Bound -Value $Value | Should -BeNullOrEmpty
  }

  # A caller passing -Cleanup through a shell or a remote runner hands it over as text (#2974).
  It 'warns for <Value> passed as text' -ForEach @(@{ Value = '$true' }, @{ Value = 'true' }, @{ Value = 'TRUE' }, @{ Value = '1' }, @{ Value = 1 }) {
    Get-CleanupParameterWarning -Bound $true -Value $Value | Should -Match '-FullCleanup'
  }

  It 'says nothing for <Value> passed as text' -ForEach @(@{ Value = '$false' }, @{ Value = 'false' }, @{ Value = '0' }, @{ Value = 0 }, @{ Value = '' }) {
    Get-CleanupParameterWarning -Bound $true -Value $Value | Should -BeNullOrEmpty
  }
}

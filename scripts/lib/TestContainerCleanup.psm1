# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Version 7.0

<#
.SYNOPSIS
    Which test containers Run-Tests.ps1 removes (#2952).

.DESCRIPTION
    Several test runs can share one Docker: a build server runs two at once, from several sessions. No run owns
    a Whizbang test container. The shared whizbang-test-postgres and whizbang-test-rabbitmq are reused by every
    run, and the Service Bus emulator pairs (whizbang-test-servicebus-<suite>-<slot>, whizbang-test-mssql-<suite>-<slot>)
    are used by one run at a time, which holds the slot and reuses what the last run left there (#3308,
    ServiceBusEmulatorHost). Testcontainers' reapers
    (testcontainers/ryuk) belong to one test process each, under a session id generated inside that process,
    and remove themselves and their containers once it ends. Nothing marks a container as created by one
    run, so a run removes none of them: removing one the run did not create breaks the other runs using it.

    The full cleanup removes every Whizbang test container and every reaper and prunes unused networks and
    volumes. It runs only when asked (-CleanupOnly, or -FullCleanup after a run) and is meant for a machine no
    other run is using.
#>

# Test-DockerAvailable
Import-Module (Join-Path $PSScriptRoot 'CiImages.psm1')

$script:WhizbangTestContainerFilter = 'name=whizbang-test-'
$script:ReaperFilter = 'ancestor=testcontainers/ryuk'

# Stops and removes each container in $Id.
function Remove-TestContainer {
  param([string[]]$Id)
  foreach ($container in $Id) {
    docker stop $container 2>&1 | Out-Null
    docker rm $container 2>&1 | Out-Null
  }
}

<#
.SYNOPSIS
    Removes every Whizbang test container (shared ones included) and every Testcontainers reaper on this machine,
    then prunes unused networks and volumes. Breaks any other test run using this Docker; run it only when asked.
    Does nothing where there is no docker at all (a runner that runs only the unit and component suites).
#>
function Invoke-FullTestContainerCleanup {
  [CmdletBinding()]
  param()
  if (-not (Test-DockerAvailable)) { return }
  Remove-TestContainer -Id @(docker ps -a --filter $script:WhizbangTestContainerFilter --format '{{.ID}}' 2>$null)
  Remove-TestContainer -Id @(docker ps -a --filter $script:ReaperFilter --format '{{.ID}}' 2>$null)
  docker network prune -f 2>&1 | Out-Null
  docker volume prune -f 2>&1 | Out-Null
}

<#
.SYNOPSIS
    The warning for a caller that passes -Cleanup:$true expecting it to remove the test containers, which it no
    longer does (#2952); $null when -Cleanup was not passed or was passed as $false. Value may be text (#2974): a
    shell or a remote runner hands `-Cleanup $false` over as the string '$false', so true, $true and 1 (in any case)
    count as true and anything else as false.
#>
function Get-CleanupParameterWarning {
  [CmdletBinding()]
  param([bool]$Bound, [object]$Value)
  if ($Bound -and "$Value".TrimStart('$') -in 'true', '1') {
    return '-Cleanup no longer removes test containers: a run removes none, since other runs on this machine may be using them (#2952). Pass -FullCleanup to remove every Whizbang test container after the run.'
  }
  return $null
}

Export-ModuleMember -Function Invoke-FullTestContainerCleanup, Get-CleanupParameterWarning

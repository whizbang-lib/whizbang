# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The shared RabbitMQ test broker is created in two places: by SharedRabbitMqContainer, and by scripts/Run-Tests.ps1 before
# the suites start. Both give it the same open files limit (#3458): with Docker's default of 1,024, a broker holding a few
# thousand queues from earlier runs cannot start again.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Fixture = Get-Content -Raw -LiteralPath (Join-Path $Root 'src' 'Whizbang.Testing' 'Containers' 'SharedRabbitMqContainer.cs')
  $script:Limit = [regex]::Match($Fixture, 'const int OPEN_FILES_LIMIT = (\d+);').Groups[1].Value

  # Every command of a script that creates the shared broker, as PowerShell parses it.
  function script:Get-BrokerCreation([string]$Path) {
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$null, [ref]$null)
    $ast.FindAll({
        param($node)
        $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'docker' -and
        $node.CommandElements[1].Extent.Text -eq 'run' -and $node.CommandElements.Extent.Text -contains 'whizbang-test-rabbitmq'
      }, $true)
  }
}

Describe 'The shared test broker''s open files limit' {
  It 'is far above Docker''s default in the fixture, which passes it to docker' {
    [int]$Limit | Should -BeGreaterOrEqual 65536
    $Fixture | Should -Match '--ulimit nofile=\{OPEN_FILES_LIMIT\}:\{OPEN_FILES_LIMIT\} '
  }

  It 'is the same when Run-Tests.ps1 creates the broker' {
    $created = @(Get-BrokerCreation (Join-Path $Root 'scripts' 'Run-Tests.ps1'))
    $created.Count | Should -Be 1
    $arguments = @($created[0].CommandElements.Extent.Text)
    $arguments | Should -Contain '--ulimit'
    $arguments[$arguments.IndexOf('--ulimit') + 1] | Should -Be "nofile=${Limit}:${Limit}"
  }

  It 'has no other script or workflow creating the broker without it' {
    $creators = @(& git -C $Root grep -lE 'name[ =]whizbang-test-rabbitmq' -- 'scripts' '.github' ':!.github/scripts/tests')
    $creators | Should -Be @('scripts/Run-Tests.ps1')
  }
}

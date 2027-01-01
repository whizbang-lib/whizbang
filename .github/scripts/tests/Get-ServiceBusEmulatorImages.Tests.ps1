# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The images CI pulls ahead of the Service Bus suite (#3127): read from the constants the fixtures use, so the pull
# step cannot drift from what the fixtures start.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Script = Join-Path $Root '.github' 'scripts' 'Get-ServiceBusEmulatorImages.ps1'

  function New-Source {
    param([string]$Text)
    $path = Join-Path $TestDrive "images-$([guid]::NewGuid().ToString('N')).cs"
    Set-Content -LiteralPath $path -Value $Text
    $path
  }
}

Describe 'Get-ServiceBusEmulatorImages' {
  It 'prints the SQL sidecar and the emulator the fixtures start' {
    $images = @(& $Script)
    $images | Should -HaveCount 2
    $images | Should -Contain 'mcr.microsoft.com/azure-messaging/servicebus-emulator:latest'
    ($images | Where-Object { $_ -like 'mcr.microsoft.com/mssql/azure-sql-db-server@sha256:*' }) | Should -HaveCount 1
  }

  It 'reads a constant whose value is on the next line' {
    $path = New-Source "public const string A =`n    `"registry.example/a:1`";`npublic const string B = `"registry.example/b@sha256:00`";"
    @(& $Script -SourcePath $path) | Should -Be @('registry.example/a:1', 'registry.example/b@sha256:00')
  }

  It 'fails when the file names no image' {
    $path = New-Source 'public static class Empty { }'
    { & $Script -SourcePath $path } | Should -Throw '*No image constant*'
  }

  It 'fails on a string constant it cannot read, rather than leaving that image unpulled' {
    $path = New-Source "public const string A = `"registry.example/a:1`";`npublic const string B = Prefix + `"b:1`";"
    { & $Script -SourcePath $path } | Should -Throw '*declares 2 string constants but only 1*'
  }
}

Describe 'The Service Bus suite pulls the emulator images first' {
  It 'pulls every image the script prints, with retries, before the tests run' {
    $workflow = Get-Content -Raw -LiteralPath (Join-Path $Root '.github' 'workflows' 'reusable-test-servicebus.yml')
    $pull = $workflow.IndexOf('Get-ServiceBusEmulatorImages.ps1')
    $pull | Should -BeGreaterThan 0
    $workflow.IndexOf('-Tag AzureServiceBus') | Should -BeGreaterThan $pull
    $step = $workflow.Substring(0, $pull)
    $step.Substring($step.LastIndexOf('- name:')) | Should -Match 'uses: nick-fields/retry@[0-9a-f]{40} '
  }
}

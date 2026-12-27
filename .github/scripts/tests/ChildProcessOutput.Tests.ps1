# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# A child process whose output is redirected and not read blocks once it has filled a pipe (64 KB on Linux): a fixture
# that waited for `docker logs` to exit before reading it hung until its start deadline (#3310), and one that read
# standard output to its end before standard error blocks the same way on a command that writes much to standard error.
# Test and sample code therefore starts a process through Whizbang.Testing's ProcessRunner, which reads both streams
# while the process runs. The few files that need their own process code are listed here with the reason.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Allowed = @{
    'src/Whizbang.Testing/Containers/ProcessRunner.cs' = 'the runner itself; ProcessRunnerTests holds it'
    'tests/Whizbang.Data.EFCore.Postgres.Tests/TestSupport/DedicatedPostgresServer.cs' = 'streams each line as it is written, from both streams at once'
    'tests/Whizbang.Data.EFCore.Postgres.Tests/TestIsolation/DedicatedPostgresServerSweepTests.cs' = 'takes an argument list; starts both readers before it waits'
    'samples/ECommerce/tools/check-prerequisites/check-prerequisites.cs' = 'a single-file program with no reference to Whizbang.Testing; starts both readers before it waits'
  }
  $script:Redirecting = @(& git -C $Root grep -lE 'RedirectStandardError *= *true' -- 'tests/*.cs' 'samples/*.cs' 'benchmarks/*.cs' 'src/Whizbang.Testing/*.cs')
}

Describe 'A child process''s output is read while it runs (#3310)' {
  It 'finds the process runner, so the check below reads something' {
    $Redirecting | Should -Contain 'src/Whizbang.Testing/Containers/ProcessRunner.cs'
  }

  It 'starts every process that redirects both streams through ProcessRunner' {
    @($Redirecting | Where-Object { -not $Allowed.ContainsKey($_) }) | Should -BeNullOrEmpty -Because 'Whizbang.Testing.Containers.ProcessRunner reads both streams while the process runs'
  }

  It 'lists no exception that is gone' {
    @($Allowed.Keys | Where-Object { $_ -notin $Redirecting }) | Should -BeNullOrEmpty
  }
}

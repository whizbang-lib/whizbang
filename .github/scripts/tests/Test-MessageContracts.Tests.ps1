# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

# The message contract gate (#3372): the real check is `whizbang contracts verify`, tested with the CLI. These tests hold
# when it is run and with what, in real repositories, with a stand-in for the CLI that records its arguments.

BeforeAll {
  $script:Gate = Join-Path $PSScriptRoot '..' 'Test-MessageContracts.ps1'
  $script:Lock = 'src/App/.whizbang/contracts/Shop.Cart/v1.json'

  function Invoke-Git { git -C $script:Repo -c user.name=Test -c user.email=test@example.invalid -c commit.gpgsign=false @args | Out-Null; if ($LASTEXITCODE) { throw "git $args failed" } }
  function Add-Commit([string]$Path, [string]$Text) {
    $file = Join-Path $script:Repo $Path
    New-Item -ItemType Directory -Force (Split-Path $file) | Out-Null
    Set-Content -Path $file -Value $Text
    Invoke-Git add --all
    Invoke-Git commit --quiet --message change
    (git -C $script:Repo rev-parse HEAD).Trim()
  }
  function Invoke-Gate([string]$Base, [string]$SharedBranch = 'develop', [int]$CliExit = 0) {
    $record = Join-Path $script:Repo '.git/cli-arguments.txt'
    Remove-Item $record -ErrorAction SilentlyContinue
    $cli = Join-Path $script:Repo '.git/cli.ps1'
    Set-Content -Path $cli -Value "`$args -join ' ' | Set-Content '$record'; exit $CliExit"
    Push-Location $script:Repo
    try { $output = pwsh -NoProfile -File $script:Gate -Base $Base -SharedBranch $SharedBranch -Cli $cli 2>&1 | Out-String } finally { Pop-Location }
    @{ Exit = $LASTEXITCODE; Output = $output; Cli = if (Test-Path $record) { (Get-Content $record -Raw).Trim() } }
  }
}

Describe 'Test-MessageContracts' {
  BeforeEach {
    $script:Repo = Join-Path ([System.IO.Path]::GetTempPath()) "whizbang-contract-gate-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $script:Repo | Out-Null
    Invoke-Git init --quiet --initial-branch=develop
    $script:Start = Add-Commit $script:Lock 'one'
  }
  AfterEach { Remove-Item -Recurse -Force $script:Repo }

  It 'passes without the CLI when no lock of the base changed' {
    Add-Commit 'src/App/Cart.cs' 'code' | Out-Null
    Add-Commit 'src/App/.whizbang/contracts/Shop.Cart/v2.json' 'two' | Out-Null
    $r = Invoke-Gate $script:Start
    $r.Exit | Should -Be 0
    $r.Cli | Should -BeNullOrEmpty
  }

  It 'runs the check when a lock of the base was <How>' -ForEach @(@{ How = 'edited' }, @{ How = 'removed' }) {
    if ($How -eq 'edited') { Add-Commit $script:Lock 'another' | Out-Null } else { Invoke-Git rm --quiet $script:Lock; Invoke-Git commit --quiet --message gone }
    $r = Invoke-Gate $script:Start
    $r.Cli | Should -Be "contracts verify --no-build --shared-branch develop --since $script:Start"
    $r.Exit | Should -Be 0
    (Invoke-Gate $script:Start -CliExit 1).Exit | Should -Be 1
  }

  It 'runs the check without an earlier commit when there was none' {
    $r = Invoke-Gate ('0' * 40)
    $r.Cli | Should -Be 'contracts verify --no-build --shared-branch develop'
  }

  It 'fails when the base is not in the clone' {
    $r = Invoke-Gate ('1' * 40)
    $r.Exit | Should -Be 1
    $r.Output | Should -Match 'not in this clone'
  }

  It 'is what the CI job runs, on the whole history, and is one of the jobs the gate waits for' {
    $ci = Get-Content (Join-Path $PSScriptRoot '..' '..' 'workflows' 'ci.yml') -Raw
    $job = [regex]::Match($ci, '(?ms)^  message-contracts:.*?(?=^  \S)').Value
    $job | Should -Match 'Test-MessageContracts\.ps1'
    $job | Should -Match 'fetch-depth: 0'
    [regex]::Match($ci, '(?ms)^  ci-result:.*?needs: \[(?<needs>[^\]]*)\]').Groups['needs'].Value | Should -Match 'message-contracts'
  }
}

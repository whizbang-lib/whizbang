# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# .github/actions/download-artifact-retry downloads an artifact in up to four attempts (#3431). A step of a composite
# action cannot have timeout-minutes, so Limit-ArtifactDownload.ps1 bounds each attempt: it starts a process of its own
# that ends the download when its time is up. These tests run it against real processes. No test waits for time to pass:
# the limit is zero where it should end a download, and an hour where the download should be over first.

BeforeAll {
  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:Limit = Join-Path $Root '.github' 'scripts' 'Limit-ArtifactDownload.ps1'
  . $Limit

  # A process that does nothing until it is ended, started by $Parent's shell and named by $Text on its command line.
  function script:Start-Idle([string]$Text) {
    Start-Process pwsh -PassThru -ArgumentList '-NoProfile', '-Command', "`"Start-Sleep 3600; '$Text'`""
  }
}

Describe 'Find-ArtifactDownload' {
  BeforeAll {
    $script:Processes = @(
      [pscustomobject]@{ Id = 11; ParentId = 1; CommandLine = '/runner/externals/node24/bin/node /work/_actions/actions/download-artifact/9000827/dist/index.js' }
      [pscustomobject]@{ Id = 12; ParentId = 1; CommandLine = 'pwsh -command . /work/_temp/step.ps1' }
      [pscustomobject]@{ Id = 21; ParentId = 2; CommandLine = 'node /other/_actions/actions/download-artifact/9000827/dist/index.js' }
      [pscustomobject]@{ Id = 13; ParentId = 1; CommandLine = 'C:\r\externals\node24\bin\node.exe C:\w\_actions\actions\download-artifact\9000827\dist\index.js' }
      [pscustomobject]@{ Id = 14; ParentId = 1; CommandLine = $null }
    )
  }

  It 'finds the download the given runner process started, on either kind of path' {
    (Find-ArtifactDownload -Processes $Processes -WorkerId 1).Id | Should -Be 11, 13
  }

  It 'leaves alone the download of another job on the same machine' {
    (Find-ArtifactDownload -Processes $Processes -WorkerId 2).Id | Should -Be 21
    Find-ArtifactDownload -Processes $Processes -WorkerId 3 | Should -BeNullOrEmpty
  }
}

Describe 'Wait-ArtifactDownloadLimit' {
  BeforeEach {
    $script:Token = Join-Path $TestDrive "$([guid]::NewGuid()).limit"
    $script:Idle = Start-Idle '_actions/actions/download-artifact/x/dist/index.js'
  }
  AfterEach {
    if (-not $Idle.HasExited) { $Idle.Kill() }
    $Idle.WaitForExit()
  }

  It 'ends the download whose time is up, and records that it did' {
    Set-Content -LiteralPath $Token -Value ''
    Wait-ArtifactDownloadLimit -Token $Token -WorkerId $PID -Seconds 0
    $Idle.WaitForExit()
    Get-Content -LiteralPath $Token | Should -Be 'stopped'
  }

  It 'does nothing when the attempt was over first: its token is gone' {
    Wait-ArtifactDownloadLimit -Token $Token -WorkerId $PID -Seconds 0
    $Idle.HasExited | Should -BeFalse
    Test-Path -LiteralPath $Token | Should -BeFalse
  }

  It 'does nothing when no download of this runner process is running' {
    Set-Content -LiteralPath $Token -Value ''
    Wait-ArtifactDownloadLimit -Token $Token -WorkerId $Idle.Id -Seconds 0
    $Idle.HasExited | Should -BeFalse
    Get-Content -LiteralPath $Token | Should -BeNullOrEmpty
  }
}

Describe 'Limit-ArtifactDownload.ps1' {
  BeforeEach { $script:State = Join-Path $TestDrive ([guid]::NewGuid()) }

  It 'names the attempt, the artifact and the limit, and leaves a watch behind' {
    $out = & $Limit -Attempt 1 -Attempts 4 -Artifact 'build-1' -Minutes 60 -StateDirectory $State
    $out | Should -Contain "Attempt 1 of 4 to download 'build-1', for at most 60 minutes."
    @(Get-ChildItem -LiteralPath $State -Filter '*.limit').Count | Should -Be 1
    & $Limit -Attempt 1 -Attempts 4 -Artifact 'build-1' -Outcome success -StateDirectory $State
  }

  # The whole of it, as the runner does it: this process stands for the runner's, with the download and the step that
  # limits it as its children, and the step has ended before the download is.
  It 'ends a download that outlives its attempt, after the step that set the limit is over' {
    $download = Start-Idle '_actions/actions/download-artifact/x/dist/index.js'
    pwsh -NoProfile -File $Limit -Attempt 1 -Attempts 4 -Artifact 'build-1' -Minutes 0 -StateDirectory $State | Out-Null
    $LASTEXITCODE | Should -Be 0
    $download.WaitForExit()
    $out = & $Limit -Attempt 2 -Attempts 4 -Artifact 'build-1' -Minutes 60 -StateDirectory $State
    $out | Should -Contain "::warning::Attempt 1 of 4 to download 'build-1' was stopped after its 60 minutes: the transfer had stalled. Trying again."
    & $Limit -Attempt 2 -Attempts 4 -Artifact 'build-1' -Outcome success -StateDirectory $State
  }

  It 'says why the attempt before failed, and clears its watch so it cannot end this attempt' {
    & $Limit -Attempt 1 -Attempts 4 -Artifact 'build-1' -Minutes 60 -StateDirectory $State | Out-Null
    $first = Get-ChildItem -LiteralPath $State -Filter '*.limit'
    $out = & $Limit -Attempt 2 -Attempts 4 -Artifact 'build-1' -Minutes 60 -StateDirectory $State
    $out | Should -Contain "::warning::Attempt 1 of 4 to download 'build-1' failed (see its log above). Trying again."
    $out | Should -Contain "Attempt 2 of 4 to download 'build-1', for at most 60 minutes."
    Test-Path -LiteralPath $first.FullName | Should -BeFalse
    & $Limit -Attempt 2 -Attempts 4 -Artifact 'build-1' -Outcome success -StateDirectory $State
  }

  It 'says an attempt that ran out of time was stopped' {
    New-Item -ItemType Directory -Path $State | Out-Null
    Set-Content -LiteralPath (Join-Path $State 'x.limit') -Value 'stopped'
    $out = & $Limit -Attempt 3 -Attempts 4 -Artifact 'build-1' -Minutes 60 -StateDirectory $State
    $out | Should -Contain "::warning::Attempt 2 of 4 to download 'build-1' was stopped after its 60 minutes: the transfer had stalled. Trying again."
    & $Limit -Attempt 3 -Attempts 4 -Artifact 'build-1' -Outcome success -StateDirectory $State
  }

  It 'after a success says which attempt it took, and clears the watch' {
    & $Limit -Attempt 1 -Attempts 4 -Artifact 'build-1' -Minutes 60 -StateDirectory $State | Out-Null
    $out = & $Limit -Attempt 1 -Attempts 4 -Artifact 'build-1' -Outcome success -StateDirectory $State
    $out | Should -Be "Downloaded 'build-1' on attempt 1 of 4."
    Get-ChildItem -LiteralPath $State -Filter '*.limit' | Should -BeNullOrEmpty
  }

  It 'after the last failure fails, naming the artifact and how often it was tried' {
    $script = "& '$Limit' -Attempt 4 -Attempts 4 -Artifact 'build-1' -Minutes 3 -Outcome failure -StateDirectory '$State'"
    $out = pwsh -NoProfile -Command $script
    $LASTEXITCODE | Should -Be 1
    $out | Should -Be "::error::Could not download 'build-1' in 4 attempts of at most 3 minutes each. The last attempt failed (see its log above). Every attempt ran on this runner; run the failed job again to use another."
  }
}

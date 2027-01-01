# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# Invoke-GhApi.ps1 runs `gh api` for the post-merge and merge-queue gates and retries a transient GitHub
# failure (HTTP 5xx, a reset connection, a timeout) with a bounded backoff (#2684). A client error (4xx), any
# other failure and a successful empty answer are results, not hiccups, and come back at once. Every test drives
# a fake `gh` (a shell script first on PATH) and injects the sleep, so nothing waits and nothing reaches GitHub.
# The fake is a POSIX shell script, so these skip on Windows; the gates that call the script run on Linux.

BeforeAll {
  $script:Script = Join-Path $PSScriptRoot '..' 'Invoke-GhApi.ps1'
  . $Script

  # A fake gh in a fresh directory. Response N is the shell snippet the Nth call runs; calls past the last
  # repeat it. Each call appends a line to calls.txt and writes its arguments, one a line, to args.txt.
  function New-FakeGh {
    param([Parameter(Mandatory)][string[]]$Responses)
    $dir = Join-Path $TestDrive "gh-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory -Path $dir | Out-Null
    $lines = @(
      '#!/bin/sh',
      "dir='$dir'",
      'echo call >> "$dir/calls.txt"',
      'printf ''%s\n'' "$@" > "$dir/args.txt"',
      'n=$(wc -l < "$dir/calls.txt" | tr -d '' '')',
      'case "$n" in'
    )
    for ($i = 0; $i -lt $Responses.Count; $i++) {
      $pattern = if ($i -eq $Responses.Count - 1) { '*' } else { "$($i + 1)" }
      $lines += "  $pattern) $($Responses[$i]) ;;"
    }
    $lines += 'esac'
    $gh = Join-Path $dir 'gh'
    Set-Content -LiteralPath $gh -Value ($lines -join "`n") -NoNewline
    chmod +x $gh
    [pscustomobject]@{ Dir = $dir; Calls = Join-Path $dir 'calls.txt'; Args = Join-Path $dir 'args.txt' }
  }

  # Runs Invoke-GhApi in this process with the fake first on PATH and the sleep recorded instead of taken.
  function Invoke-WithFakeGh {
    param([Parameter(Mandatory)]$Fake, [string[]]$Arguments = @('repos/o/r/actions/runs/1/artifacts'),
      [int]$Attempts = 4, [double]$BaseDelaySeconds = 3)
    $out = [IO.MemoryStream]::new()
    $err = [IO.StringWriter]::new()
    $sleeps = [Collections.Generic.List[double]]::new()
    $saved = $env:PATH
    try {
      $env:PATH = "$($Fake.Dir)$([IO.Path]::PathSeparator)$saved"
      $code = Invoke-GhApi -Arguments $Arguments -Attempts $Attempts -BaseDelaySeconds $BaseDelaySeconds `
        -Sleep { param($s) $sleeps.Add($s) } -StandardOutput $out -StandardError $err
    } finally {
      $env:PATH = $saved
    }
    [pscustomobject]@{
      ExitCode = $code
      Bytes    = $out.ToArray()
      Stdout   = [Text.Encoding]::UTF8.GetString($out.ToArray())
      Stderr   = $err.ToString()
      Sleeps   = @($sleeps)
      Calls    = if (Test-Path -LiteralPath $Fake.Calls) { @(Get-Content -LiteralPath $Fake.Calls).Count } else { 0 }
    }
  }

  $script:BadGateway = 'echo "gh: Bad Gateway (HTTP 502)" >&2; exit 1'
  $script:Ok = 'printf ''{"id":7}'''
}

Describe 'Invoke-GhApi retries a transient failure' -Skip:$IsWindows {
  It 'succeeds after two 502s, returning only the successful answer, after a doubling backoff' {
    $fake = New-FakeGh -Responses @(
      'echo "<html>bad gateway</html>"; echo "gh: Bad Gateway (HTTP 502)" >&2; exit 1',
      $BadGateway,
      $Ok)
    $r = Invoke-WithFakeGh -Fake $fake
    $r.ExitCode | Should -Be 0
    $r.Stdout | Should -BeExactly '{"id":7}'
    $r.Calls | Should -Be 3
    $r.Sleeps | Should -Be @(3, 6)
    $r.Stderr | Should -Match 'attempt 1 of 4 failed'
    $r.Stderr | Should -Not -Match '::error::'
  }

  It 'treats <Case> as transient' -TestCases @(
    @{ Case = 'HTTP 500'; Snippet = 'echo "gh: Server Error (HTTP 500)" >&2; exit 1' }
    @{ Case = 'HTTP 503'; Snippet = 'echo "gh: Service Unavailable (HTTP 503)" >&2; exit 1' }
    @{ Case = 'HTTP 504'; Snippet = 'echo "gh: Gateway Timeout (HTTP 504)" >&2; exit 1' }
    @{ Case = 'a reset connection'; Snippet = 'echo "Get \"https://api.github.com/x\": read tcp 10.0.0.1:1->1.2.3.4:443: read: connection reset by peer" >&2; exit 1' }
    @{ Case = 'a TLS handshake timeout'; Snippet = 'echo "Get \"https://api.github.com/x\": net/http: TLS handshake timeout" >&2; exit 1' }
    @{ Case = 'an i/o timeout'; Snippet = 'echo "dial tcp 1.2.3.4:443: i/o timeout" >&2; exit 1' }
    @{ Case = 'a client timeout'; Snippet = 'echo "context deadline exceeded (Client.Timeout exceeded while awaiting headers)" >&2; exit 1' }
    @{ Case = 'an unexpected EOF'; Snippet = 'echo "Get \"https://api.github.com/x\": unexpected EOF" >&2; exit 1' }
    @{ Case = 'a refused connection'; Snippet = 'echo "dial tcp 1.2.3.4:443: connect: connection refused" >&2; exit 1' }
  ) {
    $fake = New-FakeGh -Responses @($Snippet, $Ok)
    $r = Invoke-WithFakeGh -Fake $fake
    $r.ExitCode | Should -Be 0
    $r.Calls | Should -Be 2
    $r.Stdout | Should -BeExactly '{"id":7}'
  }

  It 'gives up after the bound with an ::error:: naming the call, and returns gh''s exit code' {
    $fake = New-FakeGh -Responses @('echo "gh: Bad Gateway (HTTP 502)" >&2; exit 4')
    $r = Invoke-WithFakeGh -Fake $fake -Arguments @('repos/o/r/actions/artifacts/9/zip') -Attempts 3 -BaseDelaySeconds 2
    $r.ExitCode | Should -Be 4
    $r.Calls | Should -Be 3
    $r.Sleeps | Should -Be @(2, 4)
    $r.Stderr | Should -Match '::error::gh api repos/o/r/actions/artifacts/9/zip failed 3 times with a transient error; last: gh: Bad Gateway \(HTTP 502\)'
  }

  It 'names the endpoint, not a flag''s value, when flags come first' {
    $fake = New-FakeGh -Responses @($BadGateway)
    $r = Invoke-WithFakeGh -Fake $fake -Arguments @('-X', 'PATCH', '-H', 'Accept: x', 'repos/o/r/issues/comments/5', '-f', 'body=b') -Attempts 2 -BaseDelaySeconds 0
    $r.Stderr | Should -Match '::error::gh api repos/o/r/issues/comments/5 failed 2 times'
  }

  It 'does not sleep with a zero delay' {
    $fake = New-FakeGh -Responses @($BadGateway, $Ok)
    $r = Invoke-WithFakeGh -Fake $fake -BaseDelaySeconds 0
    $r.ExitCode | Should -Be 0
    $r.Sleeps | Should -Be @()
  }
}

Describe 'Invoke-GhApi returns a real result at once' -Skip:$IsWindows {
  It 'fails on <Case> without a retry, passing gh''s output and exit code through' -TestCases @(
    @{ Case = 'HTTP 404'; Snippet = 'printf ''{"message":"Not Found"}''; echo "gh: Not Found (HTTP 404)" >&2; exit 1'; Error = 'Not Found \(HTTP 404\)' }
    @{ Case = 'HTTP 403'; Snippet = 'echo "gh: Resource not accessible by integration (HTTP 403)" >&2; exit 1'; Error = 'HTTP 403' }
    @{ Case = 'HTTP 410'; Snippet = 'echo "gh: Gone (HTTP 410)" >&2; exit 1'; Error = 'HTTP 410' }
    @{ Case = 'HTTP 422'; Snippet = 'echo "gh: Validation Failed (HTTP 422)" >&2; exit 1'; Error = 'HTTP 422' }
    @{ Case = 'a jq error'; Snippet = 'echo "failed to parse jq expression" >&2; exit 2'; Error = 'jq expression' }
  ) {
    $fake = New-FakeGh -Responses @($Snippet, $Ok)
    $r = Invoke-WithFakeGh -Fake $fake
    $r.ExitCode | Should -Not -Be 0
    $r.Calls | Should -Be 1
    $r.Sleeps | Should -Be @()
    $r.Stderr | Should -Match $Error
    $r.Stderr | Should -Not -Match '::error::'
  }

  It 'keeps a 4xx''s response body on stdout, as gh does' {
    $fake = New-FakeGh -Responses @('printf ''{"message":"Not Found"}''; echo "gh: Not Found (HTTP 404)" >&2; exit 1')
    (Invoke-WithFakeGh -Fake $fake).Stdout | Should -BeExactly '{"message":"Not Found"}'
  }

  It 'returns an empty answer once, as a result, not a failure' {
    $fake = New-FakeGh -Responses @('exit 0', $Ok)
    $r = Invoke-WithFakeGh -Fake $fake
    $r.ExitCode | Should -Be 0
    $r.Bytes.Length | Should -Be 0
    $r.Calls | Should -Be 1
  }

  It 'passes every argument to gh api verbatim' {
    $fake = New-FakeGh -Responses @($Ok)
    $arguments = @('repos/o/r/runs?head_sha=a&per_page=10', '--jq', '[.x[] | select(.name == "a b")][0].id // ""', '-f', 'body=$HOME "q"')
    Invoke-WithFakeGh -Fake $fake -Arguments $arguments | Out-Null
    @(Get-Content -LiteralPath $fake.Args) | Should -Be (@('api') + $arguments)
  }
}

Describe 'Invoke-GhApi.ps1 as the gates run it' -Skip:$IsWindows {
  BeforeAll {
    # Runs the script the way a workflow step does: bash, stdout redirected, the settings from the environment.
    function Invoke-FromBash {
      param([Parameter(Mandatory)]$Fake, [Parameter(Mandatory)][string]$Command)
      $env:GH_API_ATTEMPTS = '3'
      $env:GH_API_RETRY_DELAY_SECONDS = '0'
      $saved = $env:PATH
      try {
        $env:PATH = "$($Fake.Dir)$([IO.Path]::PathSeparator)$saved"
        bash -c $Command
      } finally {
        $env:PATH = $saved
        Remove-Item Env:GH_API_ATTEMPTS, Env:GH_API_RETRY_DELAY_SECONDS -ErrorAction SilentlyContinue
      }
    }
  }

  It 'writes a binary answer to a file byte for byte, after a transient failure' {
    $bytes = [byte[]](0..255) + [byte[]](13, 10, 10, 13, 0, 0, 255, 254, 239, 187, 191)
    $payload = Join-Path $TestDrive 'payload.zip'
    [IO.File]::WriteAllBytes($payload, $bytes)
    $fake = New-FakeGh -Responses @('printf "partial"; echo "gh: Bad Gateway (HTTP 502)" >&2; exit 1', "cat '$payload'")
    $target = Join-Path $TestDrive 'manifest.zip'
    Invoke-FromBash -Fake $fake -Command "pwsh -NoProfile -File '$Script' repos/o/r/actions/artifacts/9/zip > '$target'" 2>$null
    $LASTEXITCODE | Should -Be 0
    [IO.File]::ReadAllBytes($target) | Should -Be $bytes
    @(Get-Content -LiteralPath $fake.Calls).Count | Should -Be 2
  }

  It 'captures a text answer in a variable exactly' {
    $fake = New-FakeGh -Responses @('printf ''12345\n''')
    $out = Invoke-FromBash -Fake $fake -Command "ID=`$(pwsh -NoProfile -File '$Script' repos/o/r --jq '.id'); printf '[%s]' `"`$ID`""
    $out | Should -BeExactly '[12345]'
  }

  It 'reads the bound from the environment and exits with gh''s code when it gives up' {
    $fake = New-FakeGh -Responses @('echo "gh: Bad Gateway (HTTP 502)" >&2; exit 1')
    $err = Invoke-FromBash -Fake $fake -Command "pwsh -NoProfile -File '$Script' repos/o/r 2>&1 >/dev/null"
    $LASTEXITCODE | Should -Be 1
    @(Get-Content -LiteralPath $fake.Calls).Count | Should -Be 3
    ($err -join "`n") | Should -Match '::error::gh api repos/o/r failed 3 times'
  }

  It 'exits with gh''s code at once on a client error' {
    $fake = New-FakeGh -Responses @('echo "gh: Not Found (HTTP 404)" >&2; exit 1', $Ok)
    Invoke-FromBash -Fake $fake -Command "pwsh -NoProfile -File '$Script' repos/o/r >/dev/null 2>&1"
    $LASTEXITCODE | Should -Be 1
    @(Get-Content -LiteralPath $fake.Calls).Count | Should -Be 1
  }
}

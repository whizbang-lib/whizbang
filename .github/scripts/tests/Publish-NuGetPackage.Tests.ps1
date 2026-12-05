# Copyright (c) whizbang-lib contributors.
# SPDX-License-Identifier: MIT

#Requires -Modules Pester

# The push to nuget.org, one package at a time (#2839). It used to be one `dotnet nuget push "./packages/*.nupkg"`
# call: on a slow nuget.org the 78 MB CLI package outran the push's default 300-second timeout, the retry uploaded it
# again from the start, the job reached its time limit and was canceled, and every package after the CLI in the list
# was never pushed. So now:
#
#   - each package is pushed on its own, smallest first, so one large or slow package cannot hold back the others;
#   - before every attempt nuget.org's flat container is asked whether the version is already there, so a re-run
#     (or a retry after a push that timed out but landed) uploads nothing twice;
#   - every push carries an explicit --timeout sized for the largest package, and retries on its own;
#   - a failed package does not stop the ones after it; the run fails at the end when any package is missing, and
#     the step summary lists what was pushed, skipped and failed.
#
# nuget.org, dotnet, the clock and the wait are passed in.

BeforeAll {
  $script:ScriptPath = Join-Path -Path $PSScriptRoot -ChildPath '..' -AdditionalChildPath 'Publish-NuGetPackage.ps1'
  . $ScriptPath

  $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' '..')).Path
  $script:FlatContainer = 'https://api.nuget.org/v3-flatcontainer'

  # A real .nupkg: a zip holding a nuspec, padded so packages sort by size the way the test needs.
  function New-FakePackage {
    param([string]$Directory, [string]$Id, [string]$Version = '1.2.0-alpha.7', [int]$PadBytes = 0)
    $path = Join-Path $Directory "$Id.$Version.nupkg"
    $zip = [System.IO.Compression.ZipFile]::Open($path, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
      $entry = $zip.CreateEntry("$Id.nuspec")
      $writer = [System.IO.StreamWriter]::new($entry.Open())
      $writer.Write(@"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>$Id</id>
    <version>$Version</version>
  </metadata>
</package>
"@)
      $writer.Dispose()
      if ($PadBytes -gt 0) {
        # Stored, not compressed, so the padding really makes the file bigger.
        $pad = $zip.CreateEntry('pad.bin', [System.IO.Compression.CompressionLevel]::NoCompression)
        $stream = $pad.Open()
        $bytes = [byte[]]::new($PadBytes)
        [System.Random]::new(7).NextBytes($bytes)
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Dispose()
      }
    }
    finally { $zip.Dispose() }
    $path
  }

  # A fake nuget.org flat container: answers 200 for the ids in $Present (and for any id once pushed, when -Landing),
  # 404 for the rest, and throws for the ids in $Unreachable. Records every URL asked.
  function New-FakeProbe {
    param([string[]]$Present = @(), [string[]]$Unreachable = @())
    $script:Probed = [System.Collections.Generic.List[string]]::new()
    $probed = $script:Probed; $present = $Present; $unreachable = $Unreachable
    {
      param([string]$Url)
      $probed.Add($Url)
      $id = ($Url -split '/')[-3]
      if ($unreachable -contains $id) { throw "simulated network failure for $Url" }
      if ($present -contains $id) { return 200 }
      return 404
    }.GetNewClosure()
  }

  # A fake `dotnet nuget push`: records each call's arguments and answers from $ExitCodes (an id maps to a list of exit
  # codes served one per call, the last repeating); any other id succeeds.
  function New-FakePush {
    param([hashtable]$ExitCodes = @{}, [scriptblock]$OnPush)
    $script:Pushes = [System.Collections.Generic.List[object]]::new()
    $pushes = $script:Pushes; $codes = @{}; $onPush = $OnPush
    foreach ($k in $ExitCodes.Keys) { $codes[$k] = [System.Collections.Generic.Queue[int]]::new([int[]]$ExitCodes[$k]) }
    {
      param([string[]]$Arguments)
      $pushes.Add($Arguments)
      $file = Split-Path -Leaf $Arguments[2]
      if ($onPush) { & $onPush $file }
      foreach ($k in $codes.Keys) {
        if ($file -like "$k.*") {
          $q = $codes[$k]
          if ($q.Count -gt 1) { return $q.Dequeue() }
          return $q.Peek()
        }
      }
      return 0
    }.GetNewClosure()
  }

  # A clock that only moves when the fake wait or the fake push moves it.
  function New-FakeClock {
    $script:Clock = [pscustomobject]@{ Now = [datetime]::new(2026, 12, 5, 12, 0, 0, [DateTimeKind]::Utc) }
    $clock = $script:Clock
    [pscustomobject]@{
      Now   = { $clock.Now }.GetNewClosure()
      Sleep = { param([int]$Seconds) $clock.Now = $clock.Now.AddSeconds($Seconds) }.GetNewClosure()
    }
  }

  function Invoke-Set {
    param([string]$Directory, [scriptblock]$Probe, [scriptblock]$Push, [int]$Attempts = 3, [int]$TimeoutSeconds = 1200,
      [int]$BudgetSeconds = 3300, [string]$SummaryFile = '')
    # A test that needs the clock before the run makes it first; otherwise a fresh one starts at noon.
    if (-not $script:ClockBlocks) { $script:ClockBlocks = New-FakeClock }
    $clock = $script:ClockBlocks
    Publish-NuGetPackageSet -PackageDirectory $Directory -Source 'https://api.nuget.org/v3/index.json' -ApiKey 'key' `
      -FlatContainer $script:FlatContainer -TimeoutSeconds $TimeoutSeconds -Attempts $Attempts -RetryDelaySeconds 30 `
      -BudgetSeconds $BudgetSeconds -Probe $Probe -Push $Push -Now $clock.Now -Sleep $clock.Sleep -SummaryFile $SummaryFile
  }
}

Describe 'Publish-NuGetPackage.ps1' {
  BeforeEach {
    $script:Clock = $null
    $script:ClockBlocks = $null
    $script:Dir = Join-Path ([System.IO.Path]::GetTempPath()) ("nuget-push-" + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $script:Dir | Out-Null
  }

  AfterEach {
    Remove-Item -Recurse -Force -Path $script:Dir -ErrorAction SilentlyContinue
  }

  Describe 'Get-NuGetPackageIdentity' {
    It 'reads the id and version from the nuspec, not the file name' {
      $path = New-FakePackage -Directory $script:Dir -Id 'SoftwareExtravaganza.Whizbang.Core' -Version '0.4522.0-alpha.1706'
      $identity = Get-NuGetPackageIdentity -Path $path
      $identity.Id | Should -Be 'SoftwareExtravaganza.Whizbang.Core'
      $identity.Version | Should -Be '0.4522.0-alpha.1706'
    }

    It 'fails loudly for a package with no nuspec' {
      $path = Join-Path $script:Dir 'Broken.1.0.0.nupkg'
      $zip = [System.IO.Compression.ZipFile]::Open($path, [System.IO.Compression.ZipArchiveMode]::Create); $zip.Dispose()
      { Get-NuGetPackageIdentity -Path $path } | Should -Throw '*no .nuspec*'
    }
  }

  Describe 'Get-FlatContainerUrl' {
    It 'lowercases the id and version and drops build metadata, as nuget.org stores them' {
      Get-FlatContainerUrl -FlatContainer "$script:FlatContainer/" -Id 'SoftwareExtravaganza.Whizbang.CLI' -Version '1.0.0-Alpha.3+abc' |
        Should -Be "$script:FlatContainer/softwareextravaganza.whizbang.cli/1.0.0-alpha.3/softwareextravaganza.whizbang.cli.1.0.0-alpha.3.nupkg"
    }
  }

  Describe 'Test-NuGetPackagePublished' {
    It 'is true for 200, false for 404, and unknown ($null) for anything else or a failed request' {
      Test-NuGetPackagePublished -Url 'u' -Probe { 200 } | Should -BeTrue
      Test-NuGetPackagePublished -Url 'u' -Probe { 404 } | Should -BeFalse
      Test-NuGetPackagePublished -Url 'u' -Probe { 503 } | Should -BeNullOrEmpty
      Test-NuGetPackagePublished -Url 'u' -Probe { throw 'down' } | Should -BeNullOrEmpty
    }
  }

  Describe 'Get-NuGetPushArgument' {
    It 'pushes one file with an explicit timeout and skip-duplicate' {
      $arguments = Get-NuGetPushArgument -Path '/p/A.1.0.0.nupkg' -Source 'https://api.nuget.org/v3/index.json' -ApiKey 'k' -TimeoutSeconds 1200
      $arguments[0..2] | Should -Be @('nuget', 'push', '/p/A.1.0.0.nupkg')
      $joined = $arguments -join ' '
      $joined | Should -Match '--timeout 1200(\s|$)'
      $joined | Should -Match '--skip-duplicate'
      $joined | Should -Match '--source https://api.nuget.org/v3/index.json'
      $joined | Should -Match '--api-key k(\s|$)'
    }
  }

  Describe 'Publish-NuGetPackageSet' {
    It 'skips a package whose version is already on nuget.org and pushes the rest' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' | Out-Null
      $results = Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe -Present @('a')) -Push (New-FakePush)

      ($results | Where-Object Id -eq 'A').Outcome | Should -Be 'skipped'
      ($results | Where-Object Id -eq 'B').Outcome | Should -Be 'pushed'
      $script:Pushes.Count | Should -Be 1
      $script:Pushes[0][2] | Should -BeLike '*B.1.2.0-alpha.7.nupkg'
    }

    It 'passes the timeout to every push' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' | Out-Null
      Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe) -Push (New-FakePush) -TimeoutSeconds 1200 | Out-Null

      $script:Pushes.Count | Should -Be 2
      foreach ($p in $script:Pushes) { ($p -join ' ') | Should -Match '--timeout 1200(\s|$)' }
    }

    It 'pushes smallest first, so a large package cannot hold back the others' {
      New-FakePackage -Directory $script:Dir -Id 'Big' -PadBytes 200000 | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'Small' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'Medium' -PadBytes 20000 | Out-Null
      Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe) -Push (New-FakePush) | Out-Null

      @($script:Pushes | ForEach-Object { (Split-Path -Leaf $_[2]).Split('.')[0] }) | Should -Be @('Small', 'Medium', 'Big')
    }

    It 'carries on past a failed package and reports it failed after its attempts' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' -PadBytes 1000 | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'C' -PadBytes 2000 | Out-Null
      $results = Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe) -Push (New-FakePush -ExitCodes @{ B = @(1) }) -Attempts 3

      ($results | Where-Object Id -eq 'A').Outcome | Should -Be 'pushed'
      ($results | Where-Object Id -eq 'B').Outcome | Should -Be 'failed'
      ($results | Where-Object Id -eq 'B').Attempts | Should -Be 3
      ($results | Where-Object Id -eq 'C').Outcome | Should -Be 'pushed'
    }

    It 'retries a failed push and counts the attempts' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      $results = Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe) -Push (New-FakePush -ExitCodes @{ A = @(1, 0) })

      $results[0].Outcome | Should -Be 'pushed'
      $results[0].Attempts | Should -Be 2
      $script:Clock.Now | Should -Be ([datetime]::new(2026, 12, 5, 12, 0, 30, [DateTimeKind]::Utc))
    }

    It 'does not upload again a package that landed even though its push reported failure' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      $landed = [System.Collections.Generic.List[string]]::new()
      $probe = { param([string]$Url) if ($landed.Count -gt 0) { 200 } else { 404 } }.GetNewClosure()
      $push = New-FakePush -ExitCodes @{ A = @(1) } -OnPush { param($file) $landed.Add($file) }.GetNewClosure()
      $results = Invoke-Set -Directory $script:Dir -Probe $probe -Push $push

      $script:Pushes.Count | Should -Be 1
      $results[0].Outcome | Should -Be 'pushed'
      $results[0].Detail | Should -Match 'found on nuget.org'
    }

    It 'pushes anyway when nuget.org cannot say whether the version is there' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      $results = Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe -Unreachable @('a')) -Push (New-FakePush)

      $results[0].Outcome | Should -Be 'pushed'
      $script:Pushes.Count | Should -Be 1
    }

    It 'starts no attempt that could not finish inside the budget, and reports the package failed' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' -PadBytes 1000 | Out-Null
      $script:ClockBlocks = New-FakeClock
      $clock = $script:Clock
      # Every push of A takes the whole timeout and fails.
      $push = New-FakePush -ExitCodes @{ A = @(1) } -OnPush { param($file) if ($file -like 'A.*') { $clock.Now = $clock.Now.AddSeconds(1200) } }.GetNewClosure()
      $results = Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe) -Push $push -TimeoutSeconds 1200 -BudgetSeconds 2500

      # 0s: attempt 1 (to 1200s), wait to 1230s, attempt 2 would end at 2430s (fits), wait to 2460s, attempt 3 would end
      # at 3660s: past the budget, so it never starts. B would end at 3660s too: never started.
      ($results | Where-Object Id -eq 'A').Attempts | Should -Be 2
      ($results | Where-Object Id -eq 'A').Outcome | Should -Be 'failed'
      ($results | Where-Object Id -eq 'B').Outcome | Should -Be 'failed'
      ($results | Where-Object Id -eq 'B').Attempts | Should -Be 0
      ($results | Where-Object Id -eq 'B').Detail | Should -Match 'out of time'
    }

    It 'writes pushed, skipped and failed to the step summary' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' -PadBytes 1000 | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'C' -PadBytes 2000 | Out-Null
      $summary = Join-Path $script:Dir 'summary.md'
      Invoke-Set -Directory $script:Dir -Probe (New-FakeProbe -Present @('a')) -Push (New-FakePush -ExitCodes @{ C = @(1) }) -SummaryFile $summary | Out-Null

      $text = Get-Content -Raw $summary
      $text | Should -Match '\| `A` \| `1\.2\.0-alpha\.7` \| skipped \|'
      $text | Should -Match '\| `B` \| `1\.2\.0-alpha\.7` \| pushed \|'
      $text | Should -Match '\| `C` \| `1\.2\.0-alpha\.7` \| failed \|'
      $text | Should -Match '1 pushed, 1 skipped, 1 failed'
    }
  }

  Describe 'Invoke-NuGetPackagePublish' {
    It 'succeeds (0) when every package is pushed or skipped' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' | Out-Null
      $clock = New-FakeClock
      Invoke-NuGetPackagePublish -PackageDirectory $script:Dir -ApiKey 'k' -Probe (New-FakeProbe -Present @('a')) -Push (New-FakePush) `
        -Now $clock.Now -Sleep $clock.Sleep -SummaryFile '' | Should -Be 0
    }

    It 'fails (1) when any package is still missing at the end, after pushing the others' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      New-FakePackage -Directory $script:Dir -Id 'B' -PadBytes 1000 | Out-Null
      $clock = New-FakeClock
      Invoke-NuGetPackagePublish -PackageDirectory $script:Dir -ApiKey 'k' -Probe (New-FakeProbe) -Push (New-FakePush -ExitCodes @{ A = @(1) }) `
        -Now $clock.Now -Sleep $clock.Sleep -SummaryFile '' | Should -Be 1
      @($script:Pushes | Where-Object { $_[2] -like '*B.*' }).Count | Should -Be 1
    }

    It 'fails (1) when there is nothing to push' {
      $clock = New-FakeClock
      Invoke-NuGetPackagePublish -PackageDirectory $script:Dir -ApiKey 'k' -Probe (New-FakeProbe) -Push (New-FakePush) `
        -Now $clock.Now -Sleep $clock.Sleep -SummaryFile '' | Should -Be 1
    }

    It 'fails (1) without pushing when there is no API key' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      $clock = New-FakeClock
      Invoke-NuGetPackagePublish -PackageDirectory $script:Dir -ApiKey '' -Probe (New-FakeProbe) -Push (New-FakePush) `
        -Now $clock.Now -Sleep $clock.Sleep -SummaryFile '' | Should -Be 1
      $script:Pushes.Count | Should -Be 0
    }
  }

  Describe 'running the script' {
    It 'exits 1 with no API key, before touching nuget.org' {
      New-FakePackage -Directory $script:Dir -Id 'A' | Out-Null
      $saved = $env:NUGET_API_KEY
      try {
        $env:NUGET_API_KEY = ''
        $output = & pwsh -NoProfile -File $script:ScriptPath -PackageDirectory $script:Dir -SummaryFile '' 2>&1
        $LASTEXITCODE | Should -Be 1
        ($output -join "`n") | Should -Match 'No API key'
      }
      finally { $env:NUGET_API_KEY = $saved }
    }
  }

  Describe 'nuget-push.yml wiring' {
    BeforeAll {
      $script:Workflow = Get-Content -Raw (Join-Path $script:Root '.github' 'workflows' 'nuget-push.yml')
    }

    It 'pushes through the script, never one wildcard push of every package' {
      $script:Workflow | Should -Match 'Publish-NuGetPackage\.ps1'
      $script:Workflow | Should -Not -Match 'nuget push "\./packages/\*\.nupkg"'
    }

    It 'gives the push step a timeout above the script budget, and the job a timeout above the step' {
      $budget = [int]([regex]::Match($script:Workflow, '-BudgetSeconds (\d+)').Groups[1].Value)
      $budget | Should -BeGreaterThan 0
      $step = [regex]::Match($script:Workflow, '(?ms)- name: Push to NuGet.*?timeout-minutes:\s*(\d+)')
      $step.Success | Should -BeTrue
      $stepMinutes = [int]$step.Groups[1].Value
      ($stepMinutes * 60) | Should -BeGreaterThan $budget
      $job = [int]([regex]::Match($script:Workflow, '(?m)^    timeout-minutes:\s*(\d+)').Groups[1].Value)
      # The downloads (two bounded attempts of 3 minutes), the attestation and the login come before the push.
      $job | Should -BeGreaterOrEqual ($stepMinutes + 10)
    }

    It 'passes a per-push timeout sized for the largest package' {
      $timeout = [int]([regex]::Match($script:Workflow, '-TimeoutSeconds (\d+)').Groups[1].Value)
      $timeout | Should -BeGreaterOrEqual 1200
    }

    It 'still attests provenance before the push' {
      $script:Workflow.IndexOf('Attest build provenance') | Should -BeLessThan $script:Workflow.IndexOf('pwsh ./.github/scripts/Publish-NuGetPackage.ps1')
      $script:Workflow.IndexOf('NuGet Login') | Should -BeLessThan $script:Workflow.IndexOf('pwsh ./.github/scripts/Publish-NuGetPackage.ps1')
    }
  }
}
